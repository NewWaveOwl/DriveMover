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

if (args.Length is 3 or 4 && args[0] == "copy")
{
    var buffer = 64;
    if (args.Length == 4 && (!int.TryParse(args[3], out buffer) || buffer is < 1 or > 256))
    {
        Console.Error.WriteLine("Buffer must be between 1 and 256 MiB.");
        return 2;
    }

    using var cts = new CancellationTokenSource();
    Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
    try
    {
        var router = new MigrationRouter([new NativeTransferEngine()]);
        var request = new MigrationRequest(args[1], args[2], buffer, false, EnginePreference.Native);
        var result = await router.CopyAsync(request, new ConsoleProgress(), cts.Token);
        Console.WriteLine($"Verified {result.FilesVerified} files ({result.BytesVerified:N0} bytes). Originals preserved.");
        return 0;
    }
    catch (OperationCanceledException)
    {
        Console.Error.WriteLine("Copy cancelled. Finished files are preserved and can be verified on retry.");
        return 3;
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
    {
        Console.Error.WriteLine(ex.Message);
        return 1;
    }
}

Console.WriteLine("DriveMover CLI — native filesystem preview\n  drives\n  copy <source> <existing-destination-folder> [buffer-MiB]");
return args.Length == 0 ? 0 : 2;

sealed class ConsoleProgress : IProgress<MigrationProgress>
{
    public void Report(MigrationProgress value)
    {
        if (value.Phase is MigrationPhase.Scanning or MigrationPhase.Verifying or MigrationPhase.Completed)
            Console.WriteLine($"{value.Phase}: {value.VerifiedFiles}/{value.TotalFiles} files, {value.Percent:F1}%");
    }
}
