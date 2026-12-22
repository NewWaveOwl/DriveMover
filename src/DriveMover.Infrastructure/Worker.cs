using System.Diagnostics;
using System.IO.Pipes;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DriveMover.Domain;
using DriveMover.Application;
using DriveMover.Engines.Rclone;

namespace DriveMover.Infrastructure;

internal sealed record WorkerRequest(string Command, Guid Id = default, MigrationPlan? Plan = null, long? Cursor = null, int Offset = 0,
    JobState? State = null, bool Confirmed = false, Guid? AgentProfileId = null, int? BufferMiB = null, TransferSettings? Tuning = null);
internal sealed record WorkerResponse(Guid Id = default, JobPage? Page = null, JobSummary? Summary = null,
    MigrationPlan? Plan = null, VerificationPage? Verification = null, string? Error = null, IReadOnlyList<JobTelemetry>? Telemetry = null,
    string? ErrorCode = null, AgentVerificationReport? AgentReport = null, TransferStatus? Tuning = null);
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

    public async Task<Guid> SubmitAgentPlanAsync(Guid profile, Guid plan, CancellationToken token = default) =>
        (await SendAsync(new("agent-submit", plan, AgentProfileId: profile), token)).Id;

    public async Task<JobPage> ListAgentJobsAsync(Guid profile, long? before = null, CancellationToken token = default) =>
        (await SendAsync(new("agent-list", Cursor: before, AgentProfileId: profile), token)).Page ?? throw new IOException("Worker returned no agent jobs.");

    public async Task<JobSummary> GetAgentJobAsync(Guid profile, Guid job, CancellationToken token = default) =>
        (await SendAsync(new("agent-summary", job, AgentProfileId: profile), token)).Summary ?? throw new IOException("Worker returned no agent job.");

    public async Task<AgentVerificationReport> GetAgentReportAsync(Guid profile, Guid job, CancellationToken token = default) =>
        (await SendAsync(new("agent-report", job, AgentProfileId: profile), token)).AgentReport ?? throw new IOException("Worker returned no agent report.");

    public async Task PauseAgentJobAsync(Guid profile, Guid job, CancellationToken token = default) =>
        await SendAsync(new("agent-pause", job, AgentProfileId: profile), token);

    public async Task ResumeAgentJobAsync(Guid profile, Guid job, CancellationToken token = default) =>
        await SendAsync(new("agent-resume", job, AgentProfileId: profile), token);

    public async Task StopAgentJobAsync(Guid profile, Guid job, bool confirmed, CancellationToken token = default) =>
        await SendAsync(new("agent-cancel", job, Confirmed: confirmed, AgentProfileId: profile), token);

    public async Task<JobPage> ListPageAsync(long? cursor = null, CancellationToken token = default, JobState? state = null) =>
        (await SendAsync(new("list", Cursor: cursor, State: state), token)).Page ?? throw new IOException("Worker returned no job page.");

    public async Task<JobSummary> GetSummaryAsync(Guid id, CancellationToken token = default) =>
        (await SendAsync(new("summary", id), token)).Summary ?? throw new IOException("Worker job is missing.");

    public async Task<MigrationPlan> GetPlanAsync(Guid id, CancellationToken token = default) =>
        (await SendAsync(new("plan", id), token)).Plan ?? throw new IOException("Reviewed plan is missing.");

    public async Task<VerificationPage> GetVerificationPageAsync(Guid id, int offset = 0, CancellationToken token = default) =>
        (await SendAsync(new("verification", id, Offset: offset), token)).Verification ?? throw new IOException("Verification page is missing.");

    public async Task<MigrationResult?> GetResultAsync(Guid id, bool includeReceipts, CancellationToken token = default)
    {
        var job = await GetSummaryAsync(id, token);
        return await GetResultAsync(job, includeReceipts, token);
    }

    internal async Task<MigrationResult?> GetResultAsync(JobSummary job, bool includeReceipts, CancellationToken token)
    {
        if (job.Result is not { } summary) return null;
        var receipts = includeReceipts && summary.ReceiptCount.HasValue ? new List<VerifiedFile>() : null;
        var issues = new List<PlanIssue>();
        var count = Math.Max(includeReceipts ? summary.ReceiptCount ?? 0 : 0, summary.IssueCount);
        for (var offset = 0; offset < count; offset += JobStore.PageSize)
        {
            var page = await GetVerificationPageAsync(job.Id, offset, token);
            receipts?.AddRange(page.Receipts);
            issues.AddRange(page.Issues);
        }
        var current = await GetSummaryAsync(job.Id, token);
        if (current.Attempt != job.Attempt || current.State != job.State || current.Result != summary ||
            issues.Count != summary.IssueCount || receipts is not null && receipts.Count != summary.ReceiptCount)
            throw new IOException("Verification data changed during retrieval. Refresh the job and try again.");
        return new(summary.FilesVerified, summary.BytesVerified, job.Request, receipts,
            summary.BytesCopied, issues, summary.ProviderVerified);
    }

    public async Task<TransferStatus> TuneAsync(Guid id, TransferSettings? settings = null, CancellationToken token = default) =>
        (await SendAsync(new("tune", id, Tuning: settings), token)).Tuning ?? throw new IOException("Live tuning unavailable.");

    public async Task PauseAsync(Guid id, CancellationToken token = default) =>
        await SendAsync(new("pause", id), token);

    public async Task ResumeAsync(Guid id, CancellationToken token = default) =>
        await SendAsync(new("resume", id), token);

    public async Task ResumeWithBufferAsync(Guid id, int bufferMiB, CancellationToken token = default) =>
        await SendAsync(new("resume", id, BufferMiB: bufferMiB), token);

    public async Task CancelAsync(Guid id, bool confirmed, CancellationToken token = default) =>
        await SendAsync(new("cancel", id, Confirmed: confirmed), token);

    public async Task VerifyAsync(Guid id, CancellationToken token = default) =>
        await SendAsync(new("verify", id), token);

    public async Task<IReadOnlyList<JobTelemetry>> GetTelemetryAsync(Guid id, CancellationToken token = default) =>
        (await SendAsync(new("telemetry", id), token)).Telemetry ?? [];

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
        if (response.Error is not null)
        {
            if (response.ErrorCode is { } code) throw new AgentAccessException(code, response.Error);
            throw new IOException(response.Error);
        }
        return response;
    }

    private void StartWorker()
    {
        var executable = Environment.ProcessPath ?? throw new IOException("Worker executable unavailable.");
        // A detached Windows worker must not inherit a CLI caller's stdout pipe.
        // ShellExecute launches a separate hidden process without passing the caller's handles.
        var start = new ProcessStartInfo(executable) { UseShellExecute = OperatingSystem.IsWindows(),
            WindowStyle = ProcessWindowStyle.Hidden, CreateNoWindow = true };
        if (!OperatingSystem.IsWindows())
        {
            start.RedirectStandardOutput = true;
            start.RedirectStandardError = true;
            start.RedirectStandardInput = true;
        }
        if (Path.GetFileNameWithoutExtension(executable).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(Assembly.GetEntryAssembly()!.Location);
        start.ArgumentList.Add("--worker");
        start.ArgumentList.Add("--state-dir");
        start.ArgumentList.Add(root);
        using var process = Process.Start(start) ?? throw new IOException("Could not start background worker.");
        if (!OperatingSystem.IsWindows()) process.StandardInput.Close();
    }
}

public sealed class WorkerHost(AppRuntime runtime, DriveMover.Application.MigrationRouter? router = null,
    LocalNotificationService? notifications = null)
{
    private readonly object _gate = new();
    private readonly DriveMover.Application.MigrationRouter _router = router ?? runtime.Router;
    private readonly LocalNotificationService _notifications = notifications ?? runtime.Notifications;
    private ActiveJob? _active;
    private bool _shuttingDown;
    private bool _queueFaulted;
    private string? _recoveryWarning;

    public async Task RunAsync(CancellationToken token = default)
    {
        FileStream lease;
        try { lease = new FileStream(Path.Combine(runtime.Root, "worker.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException) { return; }
        using (lease)
        {
            var store = new JobStore(runtime.Root);
            store.RecoverInterrupted();
            RecoverStagingDirectories(store);
            lock (_gate)
            {
                _recoveryWarning = RecoverProcesses();
                PumpQueue(store);
            }
            try
            {
                NamedPipeServerStream CreatePipe() => new(WorkerProtocol.PipeName(runtime.Root), PipeDirection.InOut, 1,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                // Unix pipes use a listening socket. Keep it open between requests so a
                // new client cannot connect to a listener that is about to be disposed.
                using var persistentPipe = OperatingSystem.IsWindows() ? null : CreatePipe();
                while (!token.IsCancellationRequested)
                {
                    using var requestPipe = persistentPipe is null ? CreatePipe() : null;
                    var pipe = persistentPipe ?? requestPipe!;
                    await pipe.WaitForConnectionAsync(token);
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                    timeout.CancelAfter(TimeSpan.FromSeconds(30));
                    try
                    {
                        var request = await WorkerProtocol.ReadAsync<WorkerRequest>(pipe, timeout.Token);
                        WorkerResponse response;
                        try { response = Handle(store, request); }
                        catch (AgentAccessException ex) { response = new(Error: DiagnosticRedactor.Redact(ex.Message), ErrorCode: ex.Code); }
                        catch (Exception ex) when (ex is IOException or ArgumentException or InvalidOperationException or UnauthorizedAccessException or NotSupportedException)
                        { response = new(Error: DiagnosticRedactor.Redact(ex.Message)); }
                        catch (Microsoft.Data.Sqlite.SqliteException) { response = new(Error: "Worker could not read or update the job database."); }
                        try { await WorkerProtocol.WriteAsync(pipe, response, timeout.Token); }
                        catch (WorkerMessageTooLargeException ex) { await WorkerProtocol.WriteAsync(pipe, new WorkerResponse(Error: ex.Message), timeout.Token); }
                        if (request.Command == "stop" && response.Error is null) return;
                    }
                    catch (Exception ex) when (ex is IOException or JsonException or OperationCanceledException) { }
                    finally { persistentPipe?.Disconnect(); }
                }
            }
            finally
            {
                Task? completion;
                lock (_gate)
                {
                    _shuttingDown = true;
                    if (_active is { } active && active.Current.State == JobState.Running)
                        RequestInterrupt(store, active, stop: false);
                    completion = _active?.Execution;
                }
                if (completion is not null) await completion;
            }
        }
    }

    private WorkerResponse Handle(JobStore store, WorkerRequest request)
    {
        lock (_gate)
        {
            if (!_queueFaulted && _active is { } active && active.Clock.Elapsed - active.LastCheckpoint >= TimeSpan.FromSeconds(1) &&
                request.Command is "list" or "summary" or "telemetry" or "agent-list" or "agent-summary")
            {
                active.Current = active.Current with { Telemetry = active.Sample(active.Current.Progress, terminal: false) };
                store.Save(active.Current);
            }
            if (request.AgentProfileId is Guid profileId) return HandleAgent(store, request, profileId);
            switch (request.Command)
            {
                case "list":
                    PumpQueue(store);
                    return new(Page: store.ListSummaries(request.Cursor, request.State) with
                    {
                        ActiveJobId = _active?.Current.Id, Counts = store.Counts(), RecoveryWarning = _recoveryWarning
                    });
                case "summary":
                    return new(Summary: store.GetSummary(request.Id) ?? throw new IOException("Worker job is missing."));
                case "plan":
                    return new(Plan: store.GetPlan(request.Id) ?? throw new IOException("Reviewed plan is missing."));
                case "verification":
                    return new(Verification: store.GetVerificationPage(request.Id, request.Offset));
                case "telemetry":
                    return new(Telemetry: store.GetTelemetry(request.Id));
                case "stop":
                    if (_active is not null) throw new IOException("Stop or pause the running migration before stopping the worker.");
                    _shuttingDown = true;
                    return new();
                case "submit" when request.Plan is { CanStart: true } plan:
                    _router.Select(plan.Request);
                    var submitted = new StoredJob(Guid.NewGuid(), plan, JobState.Queued, QueuedProgress(plan));
                    store.Save(submitted, recordAttempt: false);
                    PumpQueue(store);
                    return new(submitted.Id);
                case "tune":
                    if (_active is not { Tuning: { } tuning } running || running.Current.Id != request.Id ||
                        running.Current.State != JobState.Running || running.Current.VerifyOnly ||
                        running.Current.Progress.Phase is MigrationPhase.Verifying or MigrationPhase.Completed)
                        throw new IOException("Select a running direct cloud copy.");
                    if (request.Tuning is { } settings) tuning.Configure(settings);
                    return new(Tuning: tuning.Status);
                case "pause":
                case "cancel":
                    if (request.Command == "cancel" && !request.Confirmed)
                        throw new IOException("Confirm stopping the migration.");
                    Interrupt(store, request.Id, request.Command == "cancel");
                    PumpQueue(store);
                    return new(request.Id);
                case "resume":
                case "verify":
                    var existing = store.Get(request.Id) ?? throw new IOException("Worker job is missing.");
                    ScheduleRetry(store, existing, request.Command == "verify", request.BufferMiB);
                    PumpQueue(store);
                    return new(request.Id);
                default:
                    throw new IOException("Unknown command or invalid reviewed plan.");
            }
        }
    }

    private WorkerResponse HandleAgent(JobStore store, WorkerRequest request, Guid profileId)
    {
        var agents = runtime.Agents;
        if (request.Command == "agent-submit")
        {
            // Use the immutable plan ID as the job ID. A lost acknowledgement or repeated
            // request across sessions cannot create another job, including after a restart.
            if (store.GetSummary(request.Id) is { } existing)
            {
                var accepted = agents.WithProfile(profileId, "submit", request.Id, profile =>
                {
                    RequireAgentJob(profile, existing);
                    return new WorkerResponse(existing.Id);
                });
                if (existing.State == JobState.Queued) PumpQueue(store);
                return accepted;
            }
            var response = agents.WithApprovedPlan(profileId, request.Id, (profile, reviewed) =>
            {
                _router.Select(reviewed.Plan.Request);
                if (reviewed.Plan.ConnectionRevision is { } revision)
            {
                var currentRevision = reviewed.Plan.Request.Engine == EnginePreference.DirectCloud ||
                    RemoteLocation.IsCloud(reviewed.Plan.Request.SourcePath) ||
                    RemoteLocation.IsCloud(reviewed.Plan.Request.DestinationPath)
                    ? runtime.CloudAuth.Revision()
                    : runtime.Connections.Revision();
                if (revision != currentRevision)
                    throw new AgentAccessException("plan_stale", "Cloud connections changed. Review a new plan.");
            }
                store.Save(new(request.Id, reviewed.Plan, JobState.Queued, QueuedProgress(reviewed.Plan),
                    AgentProfileId: profile.Id, AgentRevision: profile.Revision, AgentName: profile.Name), recordAttempt: false);
                return new WorkerResponse(request.Id);
            });
            PumpQueue(store);
            return response;
        }

        if (request.Command is not ("agent-list" or "agent-summary" or "agent-report" or "agent-pause" or "agent-resume" or "agent-cancel"))
            throw new AgentAccessException("action_denied", "This operation is not available to agents.");
        var result = agents.WithProfile(profileId, request.Command, request.Id == Guid.Empty ? null : request.Id, profile =>
        {
            if (request.Command == "agent-list")
            {
                var page = store.ListSummaries(request.Cursor, agentProfile: profile.Id, agentRevision: profile.Revision);
                if (page.Jobs.Any(job => job.State == JobState.Queued))
                {
                    PumpQueue(store);
                    page = store.ListSummaries(request.Cursor, agentProfile: profile.Id, agentRevision: profile.Revision);
                }
                var jobs = page.Jobs.Select(WithAgentRecoveryWarning).ToArray();
                return new WorkerResponse(Page: page with
                {
                    Jobs = jobs,
                    RecoveryWarning = jobs.FirstOrDefault(job => job.RecoveryWarning is not null)?.RecoveryWarning
                });
            }
            var summary = store.GetSummary(request.Id) ?? throw new AgentAccessException("job_denied", "Job is outside the agent's current authorization.");
            RequireAgentJob(profile, summary);
            if (request.Command is ("agent-summary" or "agent-report") && summary.State == JobState.Queued)
            {
                PumpQueue(store);
                summary = WithAgentRecoveryWarning(store.GetSummary(request.Id) ?? throw new IOException("Worker job is missing."));
            }
            if (request.Command == "agent-summary") return new WorkerResponse(Summary: summary);
            if (request.Command == "agent-report")
            {
                var plan = store.GetPlan(request.Id) ?? throw new IOException("Reviewed plan is missing.");
                return new WorkerResponse(AgentReport: AgentService.BuildReport(summary, plan));
            }
            if (request.Command == "agent-resume")
            {
                var job = store.Get(request.Id) ?? throw new AgentAccessException("job_denied", "Job is outside the agent's current authorization.");
                AgentPermissions.RequirePlan(profile, job.Plan);
                ScheduleRetry(store, job, verifyOnly: false);
            }
            else
            {
                if (request.Command == "agent-cancel" && !request.Confirmed)
                    throw new AgentAccessException("confirmation_required", "Confirm stopping the migration.");
                Interrupt(store, request.Id, request.Command == "agent-cancel");
            }
            return new WorkerResponse(request.Id);
        });
        if (request.Command is "agent-pause" or "agent-resume" or "agent-cancel") PumpQueue(store);
        return result;
    }

    private JobSummary WithAgentRecoveryWarning(JobSummary job) => job.State == JobState.Queued && _recoveryWarning is not null
        ? job with { RecoveryWarning = _queueFaulted
            ? "The worker could not save job state. Check DriveMover and restart the worker."
            : "Worker recovery is temporarily blocking queued migrations. Check DriveMover and retry polling." }
        : job;

    private static void RequireAgentJob(AgentProfile profile, JobSummary job)
    {
        if (job.AgentProfileId != profile.Id || job.AgentRevision != profile.Revision)
            throw new AgentAccessException("job_denied", "Job is outside the agent's current authorization.");
    }

    private static void ScheduleRetry(JobStore store, StoredJob existing, bool verifyOnly, int? bufferMiB = null)
    {
        // Each command selects the next operation independently of the last attempt.
        if (existing.State is JobState.Queued or JobState.Running)
        {
            if (bufferMiB is not null) throw new IOException("Pause the migration before changing its buffer.");
            if (existing.VerifyOnly != verifyOnly) throw new IOException("The job has already been scheduled for another operation.");
            return;
        }
        if (existing.State is JobState.Pausing or JobState.Stopping)
            throw new IOException("Wait for the current interruption to finish.");
        if (!verifyOnly && existing.State == JobState.Verified)
            throw new IOException("The verified migration is complete.");
        if (bufferMiB is int buffer)
        {
            if (verifyOnly) throw new IOException("The transfer buffer can only be changed for a copy retry.");
            var request = existing.Plan.Request with { BufferMiB = buffer };
            var parallel = DriveMover.Application.MigrationRouter.ValidateResources(request);
            existing = existing with { Plan = existing.Plan with { Request = request, EffectiveParallelTransfers = parallel } };
        }
        store.Save(existing with
        {
            State = JobState.Queued, Progress = QueuedProgress(existing.Plan),
            Error = null, Result = null, Telemetry = null, VerifyOnly = verifyOnly
        }, recordAttempt: false, replaceResourceSettings: bufferMiB is not null);
    }

    private static MigrationProgress QueuedProgress(MigrationPlan plan) =>
        new(MigrationPhase.Queued, plan.TotalBytes, 0, plan.Files.Count, 0, ActualBytesCopied: 0, VerifiedBytes: 0, SentBytes: 0);

    private void Interrupt(JobStore store, Guid id, bool stop)
    {
        if (_active is { } active && active.Current.Id == id)
        {
            RequestInterrupt(store, active, stop);
            return;
        }
        var job = store.Get(id) ?? throw new IOException("Worker job is missing.");
        if (job.State == JobState.Stopped && stop || job.State == JobState.Paused && !stop) return;
        if (job.State == JobState.Queued || stop && job.State is JobState.Paused or JobState.Failed or JobState.Blocked or JobState.Unverified)
        {
            store.Save(job with
            {
                State = stop ? JobState.Stopped : JobState.Paused,
                Progress = job.Progress with { Phase = stop ? MigrationPhase.Stopped : MigrationPhase.Paused },
                Telemetry = null
            }, recordAttempt: false);
            return;
        }
        throw new IOException("That migration cannot be interrupted in its current state.");
    }

    private static void RequestInterrupt(JobStore store, ActiveJob active, bool stop)
    {
        if (active.Current.State == JobState.Stopping || !stop && active.Current.State == JobState.Pausing) return;
        active.Current = active.Current with
        {
            State = stop ? JobState.Stopping : JobState.Pausing,
            Progress = active.Current.Progress with { Phase = stop ? MigrationPhase.Stopping : MigrationPhase.Pausing },
            Telemetry = active.Current.Telemetry is { } sample ? sample with { BytesPerSecond = 0, FilesPerSecond = 0, EtaSeconds = null } : null
        };
        store.Save(active.Current);
        active.CancellationTask ??= CancelSafelyAsync(active.Cancellation);
    }

    private static async Task CancelSafelyAsync(CancellationTokenSource cancellation)
    {
        try { await cancellation.CancelAsync(); }
        catch (AggregateException) { /* The token was cancelled; the engine owns child shutdown. */ }
    }

    private void PumpQueue(JobStore store)
    {
        if (_shuttingDown || _queueFaulted || _active is not null) return;
        var next = store.NextQueued();
        if (next is null) return;
        _recoveryWarning = RecoverProcesses();
        if (_recoveryWarning is not null) return;
        var phase = next.VerifyOnly ? MigrationPhase.Verifying : MigrationPhase.Scanning;
        var current = next with { State = JobState.Running, Attempt = next.Attempt + 1, Error = null,
            Progress = QueuedProgress(next.Plan) with { Phase = phase }, Telemetry = null };
        var active = new ActiveJob(current);
        active.Current = current with { Telemetry = active.Sample(current.Progress, terminal: false) };
        store.Save(active.Current);
        _active = active;
        active.Execution = Task.Run(() => ExecuteAsync(store, active));
    }

    private string? RecoverProcesses()
    {
        try { return runtime.OwnedProcesses.Recover(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        { return "Worker process ownership could not be established. New transfers are blocked until recovery records can be read."; }
    }

    private void RecoverStagingDirectories(JobStore store)
    {
        var candidates = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        try
        {
            if (runtime.Settings.Load().StagingDirectory is { Length: > 0 } configured)
                candidates.Add(configured);
        }
        catch (IOException) { }

        try
        {
            foreach (var job in store.ListSummaries().Jobs)
            {
                if (!string.IsNullOrWhiteSpace(job.Request.StagingDirectory))
                    candidates.Add(job.Request.StagingDirectory);
            }
        }
        catch (Exception ex) when (ex is IOException or Microsoft.Data.Sqlite.SqliteException) { }

        foreach (var directory in candidates)
        {
            try { DriveMover.Engines.Native.DiskStagingWorkspace.PurgeOwnedArtifacts(directory); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException) { }
        }
    }

    private async Task ExecuteAsync(JobStore store, ActiveJob active)
    {
        var job = active.Current;
        using var liveSettings = active.Tuning?.Attach();
        var reporter = new InlineProgress(progress =>
        {
            lock (_gate)
            {
                if (_active != active) return;
                var previous = active.Current.Progress.Phase;
                var previousInspection = active.Current.Progress.Inspection?.Stage;
                progress = progress with { TotalBytes = active.ReviewedBytes, TotalFiles = active.ReviewedFiles };
                if (active.Current.State == JobState.Pausing) progress = progress with { Phase = MigrationPhase.Pausing };
                if (active.Current.State == JobState.Stopping) progress = progress with { Phase = MigrationPhase.Stopping };
                active.Current = active.Current with { Progress = progress };
                if (active.Clock.Elapsed - active.LastCheckpoint < TimeSpan.FromSeconds(1) && previous == progress.Phase &&
                    previousInspection == progress.Inspection?.Stage) return;
                active.Current = active.Current with { Telemetry = active.Sample(progress, terminal: false) };
                store.Save(active.Current);
            }
        });

        MigrationResult? result = null;
        Exception? failure = null;
        try
        {
            result = job.VerifyOnly
                ? await _router.VerifyPlanAsync(job.Plan, reporter, active.Cancellation.Token)
                : await _router.ExecutePlanAsync(job.Plan, reporter, active.Cancellation.Token);
        }
        catch (Exception ex) { failure = ex; }

        lock (_gate)
        {
            var current = active.Current;
            if (result is not null)
            {
                var verified = result.VerificationIssues is not { Count: > 0 };
                var copied = job.VerifyOnly ? 0 : result.BytesCopied;
                result = result with { BytesCopied = copied };
                current = current with { State = verified ? JobState.Verified : JobState.Unverified, Result = result,
                    LastCopyBytes = job.VerifyOnly ? job.LastCopyBytes : copied ?? job.LastCopyBytes,
                    Progress = current.Progress with
                    {
                        Phase = verified ? MigrationPhase.Completed : MigrationPhase.Unverified,
                        TotalBytes = active.ReviewedBytes,
                        TransferredBytes = job.VerifyOnly ? result.BytesVerified : current.Progress.TransferredBytes,
                        TotalFiles = active.ReviewedFiles, VerifiedFiles = result.FilesVerified, VerifiedBytes = result.BytesVerified,
                        ActualBytesCopied = copied, RetryAt = null, Inspection = null
                    } };
            }
            else if (failure is OperationCanceledException || active.Cancellation.IsCancellationRequested)
            {
                var stopped = current.State == JobState.Stopping;
                current = current with
                {
                    State = stopped ? JobState.Stopped : JobState.Paused,
                    Progress = current.Progress with { Phase = stopped ? MigrationPhase.Stopped : MigrationPhase.Paused, RetryAt = null },
                    Error = "Interrupted files will be revalidated on retry. Completed destination files and originals are retained." +
                        (failure is OperationCanceledException && failure.Message.StartsWith("Cloud ", StringComparison.Ordinal)
                            ? " " + DiagnosticRedactor.Redact(failure.Message) : "")
                };
            }
            else
            {
                var blocked = failure is RcloneException { Failure: RcloneFailure.Overdraft or RcloneFailure.Quota or RcloneFailure.RateLimited or RcloneFailure.Authentication }
                    or DriveMover.Engines.Cloud.CloudTransportException { IsBlocking: true };
                current = current with
                {
                    State = blocked ? JobState.Blocked : JobState.Failed,
                    Progress = current.Progress with { Phase = blocked ? MigrationPhase.Blocked : MigrationPhase.Failed, RetryAt = null },
                    Error = failure is IOException or ArgumentException or NotSupportedException or UnauthorizedAccessException
                        ? DiagnosticRedactor.Redact(failure.Message) : "Worker operation failed."
                };
            }
            var errorCount = current.State is JobState.Failed or JobState.Blocked
                ? 1 : current.Result?.VerificationIssues?.Count ?? 0;
            current = current with { Telemetry = active.Sample(current.Progress, terminal: true, errorCount: errorCount) };
            try
            {
                store.Save(current);
                try { _notifications.RecordJobOutcome(current, runtime.Settings.Load()); }
                catch (IOException) { }
            }
            catch (Exception ex) when (ex is IOException or Microsoft.Data.Sqlite.SqliteException)
            {
                _queueFaulted = true;
                _recoveryWarning = "The final job state could not be saved. Restart the worker after checking its state directory.";
            }
            // Keep the single-worker slot until the engine has stopped and state is durable.
            _active = null;
            PumpQueue(store);
        }
        if (active.CancellationTask is not null) await active.CancellationTask;
        active.Cancellation.Dispose();
    }

    private sealed class ActiveJob(StoredJob job)
    {
        public StoredJob Current { get; set; } = job;
        public TransferTuning? Tuning { get; } = RemoteLocation.IsRemote(job.Plan.Request.SourcePath) && !job.VerifyOnly
            ? new TransferTuning(job.Plan.Request) : null;
        // PumpQueue initializes progress from the reviewed plan once before starting the attempt.
        public long ReviewedBytes { get; } = job.Progress.TotalBytes;
        public int ReviewedFiles { get; } = job.Progress.TotalFiles;
        public CancellationTokenSource Cancellation { get; } = new();
        public Task? Execution { get; set; }
        public Task? CancellationTask { get; set; }
        public Stopwatch Clock { get; } = Stopwatch.StartNew();
        public TimeSpan LastCheckpoint { get; private set; }
        private readonly DriveMover.Application.TransferRateTracker _rates = new();
        private readonly DriveMover.Application.InspectionRateTracker _inspectionRate = new();

        public JobTelemetry Sample(MigrationProgress progress, bool terminal, int errorCount = 0)
        {
            var elapsed = Clock.Elapsed;
            var sent = progress.SentBytes ?? progress.ActualBytesCopied ?? 0;
            var rates = !terminal && progress.Phase is MigrationPhase.Copying or MigrationPhase.Retrying
                ? _rates.Observe(elapsed, sent, progress.TransferredBytes, progress.PublishedFiles, progress.TotalBytes)
                : default;
            LastCheckpoint = elapsed;
            var inspectionRate = _inspectionRate.Observe(progress.Phase, terminal ? null : progress.Inspection, Current.Attempt, elapsed);
            var inspectionEta = DriveMover.Application.InspectionRateTracker.RemainingSeconds(progress.Inspection, inspectionRate);
            return new(DateTimeOffset.UtcNow, Current.Attempt, progress.Phase, sent,
                progress.VerifiedBytes ?? 0, Math.Max(ReviewedBytes, progress.TotalBytes),
                rates.Speed, rates.Eta, progress.RetryCount, progress.RetryAt, progress.ThrottleWaits, errorCount,
                inspectionRate, inspectionEta, rates.Files, progress.ApiWaitSeconds);
        }
    }

    private sealed class InlineProgress(Action<MigrationProgress> action) : IProgress<MigrationProgress>
    {
        public void Report(MigrationProgress value) => action(value);
    }
}
