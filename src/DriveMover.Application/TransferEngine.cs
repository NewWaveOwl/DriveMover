using DriveMover.Domain;

namespace DriveMover.Application;

public interface ITransferEngine
{
    EnginePreference Kind { get; }
    bool SupportsZeroLocalFileCopies { get; }
    Task<MigrationResult> CopyAsync(
        MigrationRequest request,
        IProgress<MigrationProgress>? progress = null,
        CancellationToken cancellationToken = default);
}

public interface IStorageDiscovery
{
    IReadOnlyList<StorageEndpoint> Discover();
}

public sealed class MigrationRouter(IEnumerable<ITransferEngine> engines)
{
    private readonly ITransferEngine[] _engines = engines.ToArray();

    public ITransferEngine Select(MigrationRequest request)
    {
        if (request.BufferMiB is < 1 or > 256)
            throw new ArgumentOutOfRangeException(nameof(request), "Buffer must be between 1 and 256 MiB.");

        var requested = request.Engine == EnginePreference.Automatic
            ? (request.ZeroLocalFileCopies ? EnginePreference.Rclone : EnginePreference.Native)
            : request.Engine;

        var engine = _engines.FirstOrDefault(e => e.Kind == requested);
        if (engine is null)
            throw new NotSupportedException($"{requested} is not configured in this build. Choose an available engine.");

        if (request.ZeroLocalFileCopies && !engine.SupportsZeroLocalFileCopies)
            throw new NotSupportedException("Zero Local File Copies requires a direct cloud engine. Mounted drives may cache data.");

        return engine;
    }

    public Task<MigrationResult> CopyAsync(MigrationRequest request, IProgress<MigrationProgress>? progress = null,
        CancellationToken cancellationToken = default) =>
        Select(request).CopyAsync(request, progress, cancellationToken);
}
