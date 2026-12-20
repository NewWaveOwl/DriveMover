using DriveMover.Application;
using DriveMover.Domain;
using DriveMover.Engines.Native;
using DriveMover.Infrastructure;
using DriveMover.Engines.Rclone;

if (args is ["--worker"])
{
    await new WorkerHost(new AppRuntime(workerProcess: true)).RunAsync();
    return 0;
}

if (args.Length > 0 && args[0] is "rclone" or "connections" or "jobs" or "pause" or "resume" or "worker")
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
                foreach (var remote in await runtime.Connections.ListAsync(cts.Token))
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
            case ["jobs"]:
                long? cursor = null;
                do
                {
                    var page = await runtime.Worker.ListPageAsync(cursor, cts.Token);
                    foreach (var job in page.Jobs)
                        Console.WriteLine($"{job.Id}\t{job.State}\t{job.Progress.Percent:F1}%\t{job.Progress.VerifiedFiles}/{job.Progress.TotalFiles}\t{job.Error}");
                    cursor = page.NextCursor;
                } while (cursor.HasValue);
                break;
            case ["jobs", "detail", var id] when Guid.TryParse(id, out var detailId):
                var detail = await runtime.Worker.GetSummaryAsync(detailId, cts.Token);
                var reviewed = await runtime.Worker.GetPlanAsync(detailId, cts.Token);
                Console.WriteLine($"{detail.Id}\t{detail.State}\t{detail.Request.SourcePath} → {detail.Request.DestinationPath}\nReviewed files: {reviewed.Files.Count:N0}; verified: {detail.Result?.FilesVerified ?? 0:N0}");
                for (var offset = 0; offset < (detail.Result?.IssueCount ?? 0); offset += JobStore.PageSize)
                    foreach (var issue in (await runtime.Worker.GetVerificationPageAsync(detailId, offset, cts.Token)).Issues)
                        Console.Error.WriteLine($"{issue.Path}: {issue.Message}");
                break;
            case ["jobs", "plan", var id] when Guid.TryParse(id, out var planId):
                var storedPlan = await runtime.Worker.GetPlanAsync(planId, cts.Token);
                Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(storedPlan, new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
                break;
            case ["pause", var id] when Guid.TryParse(id, out var jobId):
                await runtime.Worker.PauseAsync(jobId, cts.Token); break;
            case ["resume", var id] when Guid.TryParse(id, out var jobId):
                await runtime.Worker.ResumeAsync(jobId, cts.Token); break;
            case ["worker", "stop"]:
                await runtime.Worker.StopAsync(cts.Token); break;
            default: throw new ArgumentException("Unknown connection, Rclone or worker command. See CLI help.");
        }
        return 0;
    }
    catch (OperationCanceledException) { return 3; }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or InvalidOperationException or HttpRequestException)
    { Console.Error.WriteLine(ex.Message); return 1; }
}

if (args.Length == 1 && args[0] == "drives")
{
    foreach (var drive in new LocalStorageDiscovery().Discover())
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
        var request = ParseRequest(args);
        var plan = await router.PlanAsync(request, cts.Token);
        Console.WriteLine($"Selected {plan.Files.Count:N0} files ({plan.TotalBytes:N0} bytes), {plan.SkippedEntries:N0} skipped entries.");
        Console.WriteLine($"To transfer: {plan.TransferBytes:N0} bytes. Identical: {plan.IdenticalFiles}. Conflicts: {plan.Conflicts}.");
        Console.WriteLine($"Workers: {plan.EffectiveParallelTransfers} × {request.BufferMiB} MiB. {(RemoteLocation.IsRemote(request.DestinationPath) ? "Provider" : "Filesystem")} free space: {plan.AvailableBytes?.ToString("N0") ?? "unknown"}.");
        foreach (var issue in plan.Issues)
            Console.WriteLine($"{(issue.IsBlocking ? "BLOCKED" : "NOTE")}: {issue.Path}: {issue.Message}");
        foreach (var file in plan.Files.Where(file => args[0] == "plan" || file.Disposition != FileDisposition.Copy))
            Console.WriteLine($"{file.Disposition}\t{file.RelativePath}\t{file.Length}\t{file.DestinationPath}");
        if (!plan.CanStart) return 1;
        if (args[0] == "plan") return 0;

        var worker = runtime.Worker;
        var jobId = await worker.SubmitAsync(plan, cts.Token);
        Console.WriteLine($"Worker job: {jobId}");
        if (args.Contains("--detach")) return 0;
        JobSummary job;
        try
        {
            do
            {
                job = await worker.GetSummaryAsync(jobId, cts.Token);
                Console.WriteLine($"{job.State} · {job.Progress.Phase}: {job.Progress.Percent:F1}% · {job.Progress.VerifiedFiles}/{job.Progress.TotalFiles} verified");
                if (job.State is JobState.Queued or JobState.Running) await Task.Delay(1000, cts.Token);
            } while (job.State is JobState.Queued or JobState.Running);
        }
        catch (OperationCanceledException)
        {
            Console.WriteLine($"Detached from worker. Use pause {jobId} to pause the migration.");
            return 3;
        }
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
        Console.Error.WriteLine(ex.Message);
        return 1;
    }
}

Console.WriteLine("""
DriveMover CLI — local and direct cloud migration
  drives
  rclone install [official-release-archive.zip]
  connections list | test <name> | reconnect <name> | disconnect <name>
  connections connect <name> drive <drive.readonly|drive.file|drive>
  connections connect <name> yandex
  connections import <config> | export <encrypted-config>
  jobs | jobs detail <job-id> | jobs plan <job-id> | pause <job-id> | resume <job-id> | worker stop
  plan <source> <existing-destination-folder> [options]
  copy <source> <existing-destination-folder> [buffer-MiB] [options]

Options: --buffer MiB --parallel N --budget MiB
         --include 'glob;glob' --exclude 'glob;glob' --extensions 'jpg;pdf'
         --min-bytes N --max-bytes N --select 'relative;relative'
         --keep-both | --replace-approved
         --move --engine Automatic|Native|Rclone --zero-local-copies --detach
Direct cloud endpoints use rclone://name/folder. Ctrl+C detaches the CLI from a submitted worker job.
Replacement approval applies to the reviewed destination. A move requires separate interactive cleanup confirmation.
""");
return args.Length == 0 ? 0 : 2;

static MigrationRequest ParseRequest(string[] args)
{
    var buffer = 64;
    var parallel = 1;
    var budget = 256;
    var action = MigrationAction.Copy;
    var policy = ConflictPolicy.VerifyOrFail;
    var engine = EnginePreference.Automatic;
    var zero = false;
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
            case "--include": include = Value(name); break;
            case "--exclude": exclude = Value(name); break;
            case "--extensions": extensions = Value(name); break;
            case "--min-bytes": minimum = LongValue(name); break;
            case "--max-bytes": maximum = LongValue(name); break;
            case "--select": selected = Value(name).Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries); break;
            case "--keep-both": policy = ConflictPolicy.KeepBoth; break;
            case "--replace-approved": policy = ConflictPolicy.ReplaceApproved; break;
            case "--move": action = MigrationAction.MoveAfterVerification; break;
            case "--zero-local-copies": zero = true; break;
            case "--detach": break;
            case "--engine":
                if (!Enum.TryParse(Value(name), true, out engine) || !Enum.IsDefined(engine))
                    throw new ArgumentException("Choose Automatic, Native or Rclone.");
                break;
            default: throw new ArgumentException($"Unknown option {name}.");
        }
    }
    return new MigrationRequest(args[1], args[2], buffer, zero, engine, action, policy,
        new MigrationFilter(include, exclude, extensions, minimum, maximum), parallel, budget, selected);
}

sealed class ConsoleProgress : IProgress<MigrationProgress>
{
    public void Report(MigrationProgress value)
    {
        if (value.Phase is MigrationPhase.Scanning or MigrationPhase.Verifying or MigrationPhase.Completed)
            Console.WriteLine($"{value.Phase}: {value.VerifiedFiles}/{value.TotalFiles} files, {value.Percent:F1}%");
    }
}
