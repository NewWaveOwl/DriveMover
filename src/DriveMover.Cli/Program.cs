using DriveMover.Application;
using DriveMover.Domain;
using DriveMover.Engines.Native;
using DriveMover.Infrastructure;
using DriveMover.Engines.Rclone;
using System.Text.Json;
using DriveMover.Cli;

if (args is ["--worker"] or ["--worker", "--state-dir", _])
{
    await new WorkerHost(new AppRuntime(args.Length == 3 ? args[2] : null, workerProcess: true)).RunAsync();
    return 0;
}

if (args.Length > 0 && args[0] == "mcp")
{
    using var cancellation = new CancellationTokenSource();
    Console.CancelKeyPress += (_, e) => { e.Cancel = true; cancellation.Cancel(); };
    return await AgentMcpCommands.RunAsync(args[1..], cancellation.Token);
}

var json = args.Contains("--json");
args = args.Where(arg => arg != "--json").ToArray();
void WriteJson<T>(T value) => Console.WriteLine(JsonSerializer.Serialize(value, MigrationReports.Json));

if (args.Length > 0 && args[0] is "rclone" or "connections" or "jobs" or "list" or "status" or "start" or "tune" or "pause" or "resume" or "cancel" or "stop" or "verify" or "report" or "diagnostics" or "settings" or "worker" or "stats" or "notifications" or "staging")
{
    using var cts = new CancellationTokenSource();
    Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
    try
    {
        var runtime = new AppRuntime();
        switch (args)
        {
            case ["rclone", "install"]:
                await runtime.Provisioner.InstallAsync(token: cts.Token); break;
            case ["rclone", "install", var archive]:
                await runtime.Provisioner.InstallAsync(archive, cts.Token); break;
            case ["connections", "list"]:
                var remotes = await runtime.Connections.ListAsync(cts.Token);
                if (json) { WriteJson(remotes); break; }
                foreach (var remote in remotes)
                    Console.WriteLine($"{remote.Name}\t{remote.Provider}\t{remote.Scope}\t{remote.Endpoint.Path}");
                break;
            case ["connections", "connect", var name, var provider, var scope]:
                await runtime.Connections.ConnectAsync(name, provider, scope, cts.Token); break;
            case ["connections", "connect", var name, "yandex"]:
                await runtime.Connections.ConnectAsync(name, "yandex", "", cts.Token); break;
            case ["connections", "reconnect", var name]:
                await runtime.Connections.ReconnectAsync(name, cts.Token); break;
            case ["connections", "test", var name]:
                await runtime.Connections.TestAsync(name, cts.Token); break;
            case ["connections", "disconnect", var name]:
                await runtime.Connections.DisconnectAsync(name, cts.Token); break;
            case ["connections", "import", var path]:
                await runtime.Connections.ImportAsync(path, cts.Token); break;
            case ["connections", "export", var path]:
                await runtime.Connections.ExportAsync(path, cts.Token); break;
            case ["jobs", "--state", var filter] when Enum.TryParse<JobState>(filter, true, out _):
            case ["jobs"]:
            case ["list"]:
                long? cursor = null;
                var state = args.Length == 3 ? Enum.Parse<JobState>(args[2], true) : (JobState?)null;
                var summaries = new List<JobSummary>();
                do
                {
                    var page = await runtime.Worker.ListPageAsync(cursor, cts.Token, state);
                    if (json) summaries.AddRange(page.Jobs);
                    else foreach (var job in page.Jobs)
                        Console.WriteLine($"{job.Id}\t{job.State}\t{job.Progress.Percent:F1}%\t{job.Progress.VerifiedFiles}/{job.Progress.TotalFiles}\t{job.Error}");
                    cursor = page.NextCursor;
                } while (cursor.HasValue);
                if (json) WriteJson(summaries);
                break;
            case ["status", var id] when Guid.TryParse(id, out var statusId):
                var status = await runtime.Worker.GetSummaryAsync(statusId, cts.Token);
                if (json) WriteJson(status);
                else Console.WriteLine($"{status.Id}\t{status.State}\t{status.Progress.Percent:F1}%\t{status.Progress.VerifiedFiles}/{status.Progress.TotalFiles}");
                break;
            case ["start", var path]:
                await using (var stream = File.OpenRead(path))
                {
                    var plan = await JsonSerializer.DeserializeAsync<MigrationPlan>(stream, MigrationReports.Json, cts.Token)
                        ?? throw new IOException("Reviewed plan is missing.");
                    if (!plan.CanStart) throw new IOException("The reviewed plan contains blocking issues.");
                    var submitted = await runtime.Worker.SubmitAsync(plan, cts.Token);
                    if (json) WriteJson(new { Id = submitted }); else Console.WriteLine(submitted);
                }
                break;
            case ["jobs", "detail", var id] when Guid.TryParse(id, out var detailId):
                var detail = await runtime.Worker.GetSummaryAsync(detailId, cts.Token);
                if (json) { WriteJson(detail); break; }
                var reviewed = await runtime.Worker.GetPlanAsync(detailId, cts.Token);
                Console.WriteLine($"{detail.Id}\t{detail.State}\t{detail.Request.SourcePath} → {detail.Request.DestinationPath}\nReviewed files: {reviewed.Files.Count:N0}; verified: {detail.Result?.FilesVerified ?? 0:N0}");
                for (var offset = 0; offset < (detail.Result?.IssueCount ?? 0); offset += JobStore.PageSize)
                    foreach (var issue in (await runtime.Worker.GetVerificationPageAsync(detailId, offset, cts.Token)).Issues)
                        Console.Error.WriteLine($"{issue.Path}: {issue.Message}");
                break;
            case ["jobs", "plan", var id] when Guid.TryParse(id, out var planId):
                var storedPlan = await runtime.Worker.GetPlanAsync(planId, cts.Token);
                WriteJson(storedPlan);
                break;
            case ["tune", var tuningId] when Guid.TryParse(tuningId, out var activeId):
                WriteJson(await runtime.Worker.TuneAsync(activeId, token: cts.Token)); break;
            case ["tune", var tuningId, var workers, var rate, "auto" or "fixed"]
                when Guid.TryParse(tuningId, out var activeId) && int.TryParse(workers, out var concurrency) && int.TryParse(rate, out var apiRate):
                WriteJson(await runtime.Worker.TuneAsync(activeId, new(concurrency, apiRate, args[4] == "auto"), cts.Token)); break;
            case ["pause", var id] when Guid.TryParse(id, out var jobId):
                await runtime.Worker.PauseAsync(jobId, cts.Token); break;
            case ["resume", var id] when Guid.TryParse(id, out var jobId):
                await runtime.Worker.ResumeAsync(jobId, cts.Token); break;
            case ["resume", var id, "--buffer", var value] when Guid.TryParse(id, out var jobId) && int.TryParse(value, out var bufferMiB):
                await runtime.Worker.ResumeWithBufferAsync(jobId, bufferMiB, cts.Token); break;
            case ["stop" or "cancel", var id, "--yes"] when Guid.TryParse(id, out var stopId):
                await runtime.Worker.CancelAsync(stopId, true, cts.Token); break;
            case ["stop" or "cancel", _]: throw new ArgumentException("Use --yes to confirm stopping the migration.");
            case ["verify", var id] when Guid.TryParse(id, out var verifyId):
                await runtime.Worker.VerifyAsync(verifyId, cts.Token); break;
            case ["report", var id, var path, "--format", var format] when Guid.TryParse(id, out var reportId) && format is "json" or "csv":
                await MigrationReports.ExportAsync(runtime.Worker, reportId, path, format == "csv", cts.Token); break;
            case ["diagnostics", var path]:
                await MigrationReports.DiagnosticsAsync(runtime.Worker, path, cts.Token); break;
            case ["settings", "show"]:
                WriteJson(runtime.Settings.Load()); break;
            case ["settings", "set", var path]:
                await using (var stream = File.OpenRead(path))
                    runtime.Settings.Save(await JsonSerializer.DeserializeAsync<AppSettings>(stream, MigrationReports.Json, cts.Token)
                        ?? throw new IOException("Settings are missing."));
                break;
            case ["worker", "stop"]:
                await runtime.Worker.StopAsync(cts.Token); break;
            case ["stats"]:
            case ["stats", "--limit", _]:
            case ["stats", "--job", _]:
            {
                Guid? filterJob = null;
                var limit = 90;
                if (args is ["stats", "--limit", var rawLimit])
                    limit = int.TryParse(rawLimit, out var parsed) ? parsed : throw new ArgumentException("Invalid --limit value.");
                else if (args is ["stats", "--job", var rawJob])
                    filterJob = Guid.TryParse(rawJob, out var parsedId) ? parsedId : throw new ArgumentException("Invalid --job ID.");
                var stats = await TransferStatisticsService.BuildAsync(runtime.Worker, filterJob, limit, cts.Token);
                if (json) { WriteJson(stats); break; }
                Console.WriteLine($"Jobs: {stats.TotalJobs} total · {stats.VerifiedJobs} verified · {stats.FailedOrBlockedJobs} failed/blocked · {stats.ActiveOrQueuedJobs} active/queued");
                Console.WriteLine($"Verified: {stats.TotalFilesVerified:N0} files ({stats.TotalBytesVerified:N0} bytes) · Sent: {stats.TotalBytesSent:N0} bytes");
                Console.WriteLine($"Speed: peak {stats.PeakBytesPerSecond / 1048576d:F2} MiB/s · avg {stats.AverageActiveBytesPerSecond / 1048576d:F2} MiB/s · peak {stats.PeakFilesPerSecond:F1} files/s");
                Console.WriteLine($"Pacing & retries: {stats.TotalRetries} retries · {stats.TotalThrottleWaits} throttle waits · {stats.TotalApiWaitSeconds:F2}s API wait");
                break;
            }
            case ["notifications", "list"]:
            {
                var records = runtime.Notifications.List();
                if (json) { WriteJson(records); break; }
                foreach (var record in records)
                    Console.WriteLine($"{record.At:u}\t{record.Kind}\t{record.JobId}\t{record.Title}\t{record.Message}");
                break;
            }
            case ["notifications", "clear"]:
                runtime.Notifications.Clear();
                if (json) WriteJson(new { Cleared = true });
                break;
            case ["staging", "status"]:
            case ["staging", "status", _]:
            {
                var dir = args.Length == 3 ? args[2] : runtime.Settings.Load().StagingDirectory;
                if (string.IsNullOrWhiteSpace(dir))
                    throw new ArgumentException("Specify a staging directory or configure one in settings.");
                var stagingStatus = DiskStagingWorkspace.Inspect(dir);
                if (json) { WriteJson(stagingStatus); break; }
                Console.WriteLine($"{stagingStatus.WorkspacePath}\tActiveFiles={stagingStatus.ActiveStageFiles}\tUsedBytes={stagingStatus.UsedBytes}\tFreeBytes={stagingStatus.AvailableVolumeBytes}");
                break;
            }
            case ["staging", "purge"]:
            case ["staging", "purge", _]:
            {
                var dir = args.Length == 3 ? args[2] : runtime.Settings.Load().StagingDirectory;
                if (string.IsNullOrWhiteSpace(dir))
                    throw new ArgumentException("Specify a staging directory or configure one in settings.");
                var purged = DiskStagingWorkspace.PurgeOwnedArtifacts(dir);
                if (json) { WriteJson(purged); break; }
                Console.WriteLine($"Removed {purged.RemovedFiles} temporary staging files ({purged.ReclaimedBytes:N0} bytes).");
                break;
            }
            default: throw new ArgumentException("Unknown connection, Rclone or worker command. See CLI help.");
        }
        if (json && args[0] is "pause" or "resume" or "stop" or "cancel" or "verify" or "report" or "diagnostics") WriteJson(new { Accepted = true });
        return 0;
    }
    catch (OperationCanceledException) { return 3; }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or InvalidOperationException or HttpRequestException)
    { Console.Error.WriteLine(DiagnosticRedactor.Redact(ex.Message)); return ex is ArgumentException ? 2 : 1; }
    catch (JsonException) { Console.Error.WriteLine("Invalid JSON input."); return 2; }
}

if (args.Length == 1 && args[0] == "drives")
{
    var drives = new LocalStorageDiscovery().Discover();
    if (json) { WriteJson(drives); return 0; }
    foreach (var drive in drives)
        Console.WriteLine($"{drive.Name}\t{drive.ConnectionDescription}\t{drive.Path}");
    return 0;
}

if (args.Length >= 3 && args[0] is ("copy" or "plan"))
{
    using var cts = new CancellationTokenSource();
    Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
    try
    {
        var native = new NativeTransferEngine();
        var runtime = new AppRuntime();
        var router = runtime.Router;
        var request = ParseRequest(args, runtime.Settings.Load());
        var plan = await router.PlanAsync(request, cts.Token);
        if (json && args[0] == "plan") { WriteJson(plan); return plan.CanStart ? 0 : 1; }
        if (!json)
        {
        Console.WriteLine($"Selected {plan.Files.Count:N0} files ({plan.TotalBytes:N0} bytes), {plan.SkippedEntries:N0} skipped entries.");
        Console.WriteLine($"To transfer: {plan.TransferBytes:N0} bytes. Identical: {plan.IdenticalFiles}. Conflicts: {plan.Conflicts}.");
        Console.WriteLine($"Workers: {plan.EffectiveParallelTransfers} × {(MigrationRouter.UsesDoubleBuffering(plan.Request) ? "2 × " : "")}{request.BufferMiB} MiB. {(RemoteLocation.IsRemote(request.DestinationPath) ? "Provider" : "Filesystem")} free space: {plan.AvailableBytes?.ToString("N0") ?? "unknown"}.");
        foreach (var issue in plan.Issues)
            Console.WriteLine($"{(issue.IsBlocking ? "BLOCKED" : "NOTE")}: {issue.Path}: {issue.Message}");
        foreach (var file in plan.Files.Where(file => args[0] == "plan" || file.Disposition != FileDisposition.Copy))
            Console.WriteLine($"{file.Disposition}\t{file.RelativePath}\t{file.Length}\t{file.DestinationPath}");
        }
        if (!plan.CanStart) return 1;
        if (args[0] == "plan") return 0;

        var worker = runtime.Worker;
        var jobId = await worker.SubmitAsync(plan, cts.Token);
        if (!json) Console.WriteLine($"Worker job: {jobId}");
        if (args.Contains("--detach")) { if (json) WriteJson(new { Id = jobId }); return 0; }
        JobSummary job;
        try
        {
            do
            {
                job = await worker.GetSummaryAsync(jobId, cts.Token);
                if (!json) Console.WriteLine($"{job.State} · {job.Progress.Phase}: {job.Progress.Percent:F1}% · {job.Progress.VerifiedFiles}/{job.Progress.TotalFiles} verified");
                if (job.State is JobState.Queued or JobState.Running or JobState.Pausing or JobState.Stopping) await Task.Delay(1000, cts.Token);
            } while (job.State is JobState.Queued or JobState.Running or JobState.Pausing or JobState.Stopping);
        }
        catch (OperationCanceledException)
        {
            Console.Error.WriteLine($"Detached from worker. Use pause {jobId} to pause the migration.");
            return 3;
        }
        if (json) { WriteJson(job); return job.State == JobState.Verified ? 0 : job.State == JobState.Stopped ? 5 : job.State is JobState.Paused or JobState.Blocked ? 4 : 1; }
        if (job.Result is not { } result) { Console.Error.WriteLine(job.Error ?? job.State.ToString()); return 1; }
        Console.WriteLine($"{(result.ProviderVerified ? "Provider hash" : "Filesystem")} verified {result.FilesVerified} files ({result.BytesVerified:N0} bytes). Originals preserved.");
        if (!result.ProviderVerified) Console.WriteLine("Cloud-provider upload completion requires independent confirmation.");
        for (var offset = 0; offset < result.IssueCount; offset += JobStore.PageSize)
            foreach (var issue in (await worker.GetVerificationPageAsync(jobId, offset, cts.Token)).Issues)
                Console.Error.WriteLine($"{issue.Path}: {issue.Message}");
        if (job.State == JobState.Unverified) return 1;
        if (request.Action == MigrationAction.MoveAfterVerification && !Console.IsInputRedirected)
        {
            Console.WriteLine("Source cleanup is a separate operation. Confirm destination availability, including cloud upload when applicable (yes/no):");
            if (Console.ReadLine() == "yes")
            {
                Console.WriteLine("Source deletion may be permanent. Type DELETE to confirm removal of verified source files:");
                if (Console.ReadLine() == "DELETE")
                {
                    var receipts = await worker.GetResultAsync(jobId, includeReceipts: true, cts.Token)
                        ?? throw new IOException("Verification receipts are missing.");
                    var cleanup = await native.CleanupAsync(receipts, "DELETE", true, cts.Token);
                    Console.WriteLine($"Cleanup removed {cleanup.DeletedFiles} files; {cleanup.AlreadyAbsentFiles} were already absent.");
                    foreach (var issue in cleanup.Issues) Console.Error.WriteLine($"{issue.Path}: {issue.Message}");
                    return cleanup.Issues.Count == 0 ? 0 : 1;
                }
            }
        }
        return 0;
    }
    catch (OperationCanceledException)
    {
        Console.Error.WriteLine("Migration cancelled. Completed files are preserved and can be verified on retry.");
        return 3;
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException or InvalidOperationException)
    {
        Console.Error.WriteLine(DiagnosticRedactor.Redact(ex.Message));
        return ex is ArgumentException ? 2 : 1;
    }
}

Console.WriteLine("""
DriveMover CLI — local and direct cloud migration
  drives
  rclone install [official-release-archive.zip]
  tune <job-id> [<parallel> <api-requests-per-second> auto|fixed]
  connections list | test <name> | reconnect <name> | disconnect <name>
  connections connect <name> drive <drive.readonly|drive.file|drive>
  connections connect <name> yandex
  connections import <config> | export <encrypted-config>
  jobs [--state State] | status <job-id> | jobs detail <job-id> | jobs plan <job-id>
  start <reviewed-plan.json> | pause <job-id> | resume <job-id> [--buffer MiB] | stop <job-id> --yes
  verify <job-id> | report <job-id> <path> --format json|csv | diagnostics <path>
  stats [--job <job-id> | --limit N] | notifications list | notifications clear
  staging status [dir] | staging purge [dir]
  settings show | settings set <settings.json> | worker stop
  mcp help | mcp profiles | mcp config <profile-id> codex|claude
  plan <source> <existing-destination-folder> [options]
  copy <source> <existing-destination-folder> [buffer-MiB] [options]

Options: --buffer MiB --parallel N --budget MiB --bwlimit MiB/s --api-rate N --json
         --include 'glob;glob' --exclude 'glob;glob' --extensions 'jpg;pdf'
         --min-bytes N --max-bytes N --select 'relative;relative'
         --keep-both | --replace-approved
         --staging-dir <existing-folder> --staging-budget <MiB> --no-staging
         --move --engine Automatic|Native|Rclone|DirectCloud --zero-local-copies --detach
Direct cloud endpoints use rclone://name/folder or cloud://name/folder. Ctrl+C detaches the CLI from a submitted worker job.
Replacement approval applies to the reviewed destination. A move requires separate interactive cleanup confirmation.
""");
return args.Length == 0 ? 0 : 2;

static MigrationRequest ParseRequest(string[] args, AppSettings defaults)
{
    var buffer = defaults.BufferMiB;
    var parallel = defaults.ParallelTransfers;
    var budget = defaults.MemoryBudgetMiB;
    var bandwidth = defaults.BandwidthLimitMiB;
    var apiRate = defaults.ApiRequestsPerSecond;
    var action = MigrationAction.Copy;
    var policy = ConflictPolicy.VerifyOrFail;
    var engine = defaults.Engine;
    var zero = defaults.ZeroLocalFileCopies;
    var stagingDir = !zero && defaults.EnableDiskStaging && !RemoteLocation.IsRemote(args[1]) && !RemoteLocation.IsRemote(args[2])
        ? defaults.StagingDirectory : null;
    var stagingBudget = stagingDir is not null ? defaults.StagingBudgetMiB : 0;
    string include = "", exclude = "", extensions = "";
    long? minimum = null, maximum = null;
    string[]? selected = null;
    var index = 3;
    if (index < args.Length && int.TryParse(args[index], out var positionalBuffer))
    {
        buffer = positionalBuffer;
        index++;
    }
    string Value(string name)
    {
        if (++index >= args.Length) throw new ArgumentException($"Missing value for {name}.");
        return args[index];
    }
    int IntValue(string name) => int.TryParse(Value(name), out var n) ? n : throw new ArgumentException($"Invalid value for {name}.");
    long LongValue(string name) => long.TryParse(Value(name), out var n) ? n : throw new ArgumentException($"Invalid value for {name}.");
    for (; index < args.Length; index++)
    {
        var name = args[index];
        switch (name)
        {
            case "--buffer": buffer = IntValue(name); break;
            case "--parallel": parallel = IntValue(name); break;
            case "--budget": budget = IntValue(name); break;
            case "--bwlimit": bandwidth = IntValue(name); break;
            case "--api-rate": apiRate = IntValue(name); break;
            case "--include": include = Value(name); break;
            case "--exclude": exclude = Value(name); break;
            case "--extensions": extensions = Value(name); break;
            case "--min-bytes": minimum = LongValue(name); break;
            case "--max-bytes": maximum = LongValue(name); break;
            case "--select": selected = Value(name).Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries); break;
            case "--keep-both": policy = ConflictPolicy.KeepBoth; break;
            case "--replace-approved": policy = ConflictPolicy.ReplaceApproved; break;
            case "--move": action = MigrationAction.MoveAfterVerification; break;
            case "--zero-local-copies": zero = true; stagingDir = null; stagingBudget = 0; break;
            case "--staging-dir": stagingDir = Value(name); break;
            case "--staging-budget": stagingBudget = IntValue(name); break;
            case "--no-staging": stagingDir = null; stagingBudget = 0; break;
            case "--detach": break;
            case "--engine":
                if (!Enum.TryParse(Value(name), true, out engine) || !Enum.IsDefined(engine))
                    throw new ArgumentException("Choose Automatic, Native, Rclone or DirectCloud.");
                break;
            default: throw new ArgumentException($"Unknown option {name}.");
        }
    }
    return new MigrationRequest(args[1], args[2], buffer, zero, engine, action, policy,
        new MigrationFilter(include, exclude, extensions, minimum, maximum), parallel, budget, selected, bandwidth, apiRate,
        stagingDir, stagingBudget);
}

sealed class ConsoleProgress : IProgress<MigrationProgress>
{
    public void Report(MigrationProgress value)
    {
        if (value.Phase is MigrationPhase.Scanning or MigrationPhase.Verifying or MigrationPhase.Completed)
            Console.WriteLine($"{value.Phase}: {value.VerifiedFiles}/{value.TotalFiles} files, {value.Percent:F1}%");
    }
}
