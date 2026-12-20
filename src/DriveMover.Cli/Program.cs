using DriveMover.Application;
using DriveMover.Domain;
using DriveMover.Engines.Native;
using DriveMover.Infrastructure;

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
        var router = new MigrationRouter([native]);
        var request = ParseRequest(args);
        var plan = await router.PlanAsync(request, cts.Token);
        Console.WriteLine($"Selected {plan.Files.Count:N0} files ({plan.TotalBytes:N0} bytes), {plan.SkippedEntries:N0} skipped entries.");
        Console.WriteLine($"To transfer: {plan.TransferBytes:N0} bytes. Identical: {plan.IdenticalFiles}. Conflicts: {plan.Conflicts}.");
        Console.WriteLine($"Workers: {plan.EffectiveParallelTransfers} × {request.BufferMiB} MiB. Filesystem free space: {plan.AvailableBytes?.ToString("N0") ?? "unknown"}.");
        foreach (var issue in plan.Issues)
            Console.WriteLine($"{(issue.IsBlocking ? "BLOCKED" : "NOTE")}: {issue.Path}: {issue.Message}");
        foreach (var file in plan.Files.Where(file => args[0] == "plan" || file.Disposition != FileDisposition.Copy))
            Console.WriteLine($"{file.Disposition}\t{file.RelativePath}\t{file.Length}\t{file.DestinationPath}");
        if (!plan.CanStart) return 1;
        if (args[0] == "plan") return 0;

        var result = await router.ExecutePlanAsync(plan, new ConsoleProgress(), cts.Token);
        Console.WriteLine($"Filesystem verified {result.FilesVerified} files ({result.BytesVerified:N0} bytes). Originals preserved.");
        Console.WriteLine("Cloud-provider upload completion requires independent confirmation.");
        if (request.Action == MigrationAction.MoveAfterVerification && !Console.IsInputRedirected)
        {
            Console.WriteLine("Source cleanup is a separate operation. Confirm destination availability, including cloud upload when applicable (yes/no):");
            if (Console.ReadLine() == "yes")
            {
                Console.WriteLine("Source deletion may be permanent. Type DELETE to confirm removal of verified source files:");
                if (Console.ReadLine() == "DELETE")
                {
                    var cleanup = await native.CleanupAsync(result, "DELETE", true, cts.Token);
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
DriveMover CLI — native filesystem migration
  drives
  plan <source> <existing-destination-folder> [options]
  copy <source> <existing-destination-folder> [buffer-MiB] [options]

Options: --buffer MiB --parallel N --budget MiB
         --include 'glob;glob' --exclude 'glob;glob' --extensions 'jpg;pdf'
         --min-bytes N --max-bytes N --select 'relative;relative'
         --keep-both | --replace-approved
         --move --engine Automatic|Native|Rclone --zero-local-copies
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