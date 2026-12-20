using System.Diagnostics;
using System.IO.Pipes;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DriveMover.Domain;
using DriveMover.Engines.Rclone;

namespace DriveMover.Infrastructure;

internal sealed record WorkerRequest(string Command, Guid Id = default, MigrationPlan? Plan = null, long? Cursor = null, int Offset = 0);
internal sealed record WorkerResponse(Guid Id = default, JobPage? Page = null, JobSummary? Summary = null,
    MigrationPlan? Plan = null, VerificationPage? Verification = null, string? Error = null);
internal sealed class WorkerMessageTooLargeException() : IOException("Migration metadata exceeds the worker message limit.");

internal static class WorkerProtocol
{
    public static string PipeName(string root) => "DriveMover-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
        OperatingSystem.IsWindows() ? root.ToUpperInvariant() : root)))[..24];

    public static async Task WriteAsync<T>(Stream stream, T data, CancellationToken token)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(data);
        if (bytes.Length > 64 * 1024 * 1024) throw new WorkerMessageTooLargeException();
        await stream.WriteAsync(BitConverter.GetBytes(bytes.Length), token);
        await stream.WriteAsync(bytes, token);
        await stream.FlushAsync(token);
    }

    public static async Task<T> ReadAsync<T>(Stream stream, CancellationToken token)
    {
        var header = new byte[4];
        await stream.ReadExactlyAsync(header, token);
        var size = BitConverter.ToInt32(header);
        if (size <= 0 || size > 64 * 1024 * 1024) throw new IOException("Invalid worker message size.");
        var bytes = new byte[size];
        await stream.ReadExactlyAsync(bytes, token);
        return JsonSerializer.Deserialize<T>(bytes) ?? throw new IOException("Invalid worker message.");
    }
}

public sealed class WorkerClient(string root)
{
    public async Task<Guid> SubmitAsync(MigrationPlan plan, CancellationToken token = default) =>
        (await SendAsync(new("submit", Plan: plan), token)).Id;

    public async Task<JobPage> ListPageAsync(long? cursor = null, CancellationToken token = default) =>
        (await SendAsync(new("list", Cursor: cursor), token)).Page ?? throw new IOException("Worker returned no job page.");

    public async Task<JobSummary> GetSummaryAsync(Guid id, CancellationToken token = default) =>
        (await SendAsync(new("summary", id), token)).Summary ?? throw new IOException("Worker job is missing.");

    public async Task<MigrationPlan> GetPlanAsync(Guid id, CancellationToken token = default) =>
        (await SendAsync(new("plan", id), token)).Plan ?? throw new IOException("Reviewed plan is missing.");

    public async Task<VerificationPage> GetVerificationPageAsync(Guid id, int offset = 0, CancellationToken token = default) =>
        (await SendAsync(new("verification", id, Offset: offset), token)).Verification ?? throw new IOException("Verification page is missing.");

    public async Task<MigrationResult?> GetResultAsync(Guid id, bool includeReceipts, CancellationToken token = default)
    {
        var job = await GetSummaryAsync(id, token);
        if (job.Result is not { } summary) return null;
        var receipts = includeReceipts && summary.ReceiptCount.HasValue ? new List<VerifiedFile>() : null;
        var issues = new List<PlanIssue>();
        var count = Math.Max(includeReceipts ? summary.ReceiptCount ?? 0 : 0, summary.IssueCount);
        for (var offset = 0; offset < count; offset += JobStore.PageSize)
        {
            var page = await GetVerificationPageAsync(id, offset, token);
            receipts?.AddRange(page.Receipts);
            issues.AddRange(page.Issues);
        }
        if (issues.Count != summary.IssueCount || receipts is not null && receipts.Count != summary.ReceiptCount)
            throw new IOException("Verification data changed during retrieval. Refresh the job and try again.");
        return new(summary.FilesVerified, summary.BytesVerified, job.Request, receipts,
            summary.BytesCopied, issues, summary.ProviderVerified);
    }

    public async Task PauseAsync(Guid id, CancellationToken token = default) =>
        await SendAsync(new("pause", id), token);

    public async Task ResumeAsync(Guid id, CancellationToken token = default) =>
        await SendAsync(new("resume", id), token);

    public async Task StopAsync(CancellationToken token = default) => await SendAsync(new("stop"), token);

    private async Task<WorkerResponse> SendAsync(WorkerRequest request, CancellationToken token)
    {
        using var pipe = new NamedPipeClientStream(".", WorkerProtocol.PipeName(root), PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        try { await pipe.ConnectAsync(300, token); }
        catch (TimeoutException)
        {
            StartWorker();
            await pipe.ConnectAsync(10000, token);
        }
        await WorkerProtocol.WriteAsync(pipe, request, token);
        var response = await WorkerProtocol.ReadAsync<WorkerResponse>(pipe, token);
        if (response.Error is not null) throw new IOException(response.Error);
        return response;
    }

    private void StartWorker()
    {
        var executable = Environment.ProcessPath ?? throw new IOException("Worker executable unavailable.");
        var start = new ProcessStartInfo(executable) { UseShellExecute = false, CreateNoWindow = true };
        if (Path.GetFileNameWithoutExtension(executable).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(Assembly.GetEntryAssembly()!.Location);
        start.ArgumentList.Add("--worker");
        start.Environment["DRIVEMOVER_STATE_DIR"] = root;
        using var process = Process.Start(start) ?? throw new IOException("Could not start background worker.");
    }
}

public sealed class WorkerHost(AppRuntime runtime)
{
    private readonly object _gate = new();
    private CancellationTokenSource? _activeCancellation;
    private Guid _activeId;

    public async Task RunAsync(CancellationToken token = default)
    {
        // The exclusive lock survives UI/CLI disconnect and is released automatically on process exit.
        FileStream lease;
        try { lease = new FileStream(Path.Combine(runtime.Root, "worker.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException) { return; }
        using (lease)
        {
            RecoverProcesses();
            var store = new JobStore(runtime.Root);
            store.RecoverInterrupted();
            while (!token.IsCancellationRequested)
            {
                using var pipe = new NamedPipeServerStream(WorkerProtocol.PipeName(runtime.Root), PipeDirection.InOut, 1,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await pipe.WaitForConnectionAsync(token);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeout.CancelAfter(TimeSpan.FromSeconds(30));
                try
                {
                    var request = await WorkerProtocol.ReadAsync<WorkerRequest>(pipe, timeout.Token);
                    WorkerResponse response;
                    try { response = Handle(store, request); }
                    catch (Exception ex) when (ex is IOException or ArgumentException or InvalidOperationException)
                    { response = new(Error: ex.Message); }
                    catch (Microsoft.Data.Sqlite.SqliteException) { response = new(Error: "Worker could not read or update the job database."); }
                    try { await WorkerProtocol.WriteAsync(pipe, response, timeout.Token); }
                    catch (WorkerMessageTooLargeException ex) { await WorkerProtocol.WriteAsync(pipe, new WorkerResponse(Error: ex.Message), timeout.Token); }
                    if (request.Command == "stop" && response.Error is null) return;
                }
                catch (Exception ex) when (ex is IOException or JsonException or OperationCanceledException) { }
            }
        }
    }

    private WorkerResponse Handle(JobStore store, WorkerRequest request)
    {
        lock (_gate)
        {
            if (request.Command == "list") return new(Page: store.ListSummaries(request.Cursor) with { ActiveJobId = _activeId == Guid.Empty ? null : _activeId });
            if (request.Command == "summary") return new(Summary: store.GetSummary(request.Id) ?? throw new IOException("Worker job is missing."));
            if (request.Command == "plan") return new(Plan: store.GetPlan(request.Id) ?? throw new IOException("Reviewed plan is missing."));
            if (request.Command == "verification") return new(Verification: store.GetVerificationPage(request.Id, request.Offset));
            if (request.Command == "pause")
            {
                if (_activeId != request.Id || _activeCancellation is null) throw new IOException("Job is not running.");
                _activeCancellation.Cancel();
                return new(request.Id);
            }
            if (_activeCancellation is not null) throw new IOException("A migration is already running.");
            if (request.Command == "stop") return new();
            if (RecoverProcesses() is { } recoveryError) throw new IOException(recoveryError);
            StoredJob job;
            if (request.Command == "submit" && request.Plan is { CanStart: true } plan)
            {
                runtime.Router.Select(plan.Request);
                job = new(Guid.NewGuid(), plan, JobState.Queued,
                    new(MigrationPhase.Scanning, plan.TotalBytes, 0, plan.Files.Count, 0));
                store.Save(job);
            }
            else if (request.Command == "resume")
            {
                job = store.Get(request.Id) is { State: JobState.Paused or JobState.Failed or JobState.Blocked } existing
                    ? existing : throw new IOException("Only paused, blocked or failed jobs can resume.");
            }
            else throw new IOException("Unknown command or invalid reviewed plan.");
            _activeCancellation = new();
            _activeId = job.Id;
            _ = ExecuteAsync(store, job, _activeCancellation);
            return new(job.Id);
        }
    }

    private string? RecoverProcesses()
    {
        try { return runtime.OwnedProcesses.Recover(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        { return "Worker process ownership could not be established. New transfers are blocked until the recovery records can be read."; }
    }

    private async Task ExecuteAsync(JobStore store, StoredJob job, CancellationTokenSource cancellation)
    {
        // Yield so IPC can return the durable job ID before the engine begins scanning.
        await Task.Yield();
        var current = job with { State = JobState.Running, Attempt = job.Attempt + 1, Error = null };
        var sync = new object();
        var last = DateTime.MinValue;
        var reporter = new InlineProgress(progress =>
        {
            lock (sync)
            {
                current = current with { Progress = progress };
                if (DateTime.UtcNow - last < TimeSpan.FromSeconds(1)) return;
                store.Save(current);
                last = DateTime.UtcNow;
            }
        });
        try
        {
            store.Save(current);
            var result = await runtime.Router.ExecutePlanAsync(job.Plan, reporter, cancellation.Token);
            var verified = result.VerificationIssues is not { Count: > 0 };
            current = current with { State = verified ? JobState.Verified : JobState.Unverified, Result = result,
                Progress = new(verified ? MigrationPhase.Completed : MigrationPhase.Unverified, job.Plan.TotalBytes,
                    job.Plan.TotalBytes, job.Plan.Files.Count, result.FilesVerified, ActualBytesCopied: result.BytesCopied) };
        }
        catch (OperationCanceledException)
        {
            current = current with { State = JobState.Paused, Progress = current.Progress with { Phase = MigrationPhase.Paused } };
        }
        catch (RcloneException ex) when (ex.Failure is RcloneFailure.Quota or RcloneFailure.RateLimited or RcloneFailure.Authentication)
        {
            current = current with { State = JobState.Blocked, Progress = current.Progress with { Phase = MigrationPhase.Blocked }, Error = ex.Message };
        }
        catch (Exception ex)
        {
            current = current with { State = JobState.Failed, Progress = current.Progress with { Phase = MigrationPhase.Failed },
                Error = ex is IOException or ArgumentException or NotSupportedException or UnauthorizedAccessException ? ex.Message : "Worker operation failed." };
        }
        finally
        {
            lock (_gate)
            {
                try { store.Save(current); }
                finally { cancellation.Dispose(); _activeCancellation = null; _activeId = Guid.Empty; }
            }
        }
    }

    private sealed class InlineProgress(Action<MigrationProgress> action) : IProgress<MigrationProgress>
    {
        public void Report(MigrationProgress value) => action(value);
    }
}
