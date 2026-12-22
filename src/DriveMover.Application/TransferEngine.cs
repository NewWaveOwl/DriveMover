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
    Task<MigrationPlan> PlanAsync(MigrationRequest request, CancellationToken cancellationToken = default);
    Task<MigrationResult> ExecutePlanAsync(MigrationPlan plan, IProgress<MigrationProgress>? progress = null,
        CancellationToken cancellationToken = default);
    Task<MigrationResult> VerifyPlanAsync(MigrationPlan plan, IProgress<MigrationProgress>? progress = null,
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
        ValidateResources(request);

        var sourceRemote = RemoteLocation.IsRemote(request.SourcePath);
        var destinationRemote = RemoteLocation.IsRemote(request.DestinationPath);
        var sourceCloud = RemoteLocation.IsCloud(request.SourcePath);
        var destinationCloud = RemoteLocation.IsCloud(request.DestinationPath);
        var requested = request.Engine == EnginePreference.Automatic
            ? (sourceCloud || destinationCloud
                ? EnginePreference.DirectCloud
                : request.ZeroLocalFileCopies || sourceRemote || destinationRemote ? EnginePreference.Rclone : EnginePreference.Native)
            : request.Engine;

        var engine = _engines.FirstOrDefault(e => e.Kind == requested);
        if (engine is null)
            throw new NotSupportedException($"{requested} is not configured in this build. Choose an available engine.");

        if (request.ZeroLocalFileCopies && !engine.SupportsZeroLocalFileCopies)
            throw new NotSupportedException("Zero Local File Copies requires a direct cloud engine. Mounted drives may cache data.");
        if (!string.IsNullOrWhiteSpace(request.StagingDirectory) && requested != EnginePreference.Native)
            throw new NotSupportedException("Temporary disk staging is supported only for native filesystem migrations. Direct cloud engines stream in RAM.");

        if (requested == EnginePreference.Rclone && (!RemoteLocation.IsRclone(request.SourcePath) || !RemoteLocation.IsRclone(request.DestinationPath)))
            throw new NotSupportedException("Direct transfers require two named rclone:// cloud endpoints.");
        if (requested == EnginePreference.DirectCloud && (!sourceRemote || !destinationRemote))
            throw new NotSupportedException("Direct cloud transfers require two named cloud endpoints.");
        if (requested == EnginePreference.Native && (sourceRemote || destinationRemote))
            throw new NotSupportedException("Direct cloud endpoints require a direct cloud engine.");

        return engine;
    }

    public Task<MigrationResult> CopyAsync(MigrationRequest request, IProgress<MigrationProgress>? progress = null,
        CancellationToken cancellationToken = default) =>
        Select(request).CopyAsync(request, progress, cancellationToken);

    public Task<MigrationPlan> PlanAsync(MigrationRequest request, CancellationToken cancellationToken = default) =>
        Select(request).PlanAsync(request, cancellationToken);

    public Task<MigrationResult> ExecutePlanAsync(MigrationPlan plan, IProgress<MigrationProgress>? progress = null,
        CancellationToken cancellationToken = default) =>
        Select(plan.Request).ExecutePlanAsync(plan, progress, cancellationToken);

    public Task<MigrationResult> VerifyPlanAsync(MigrationPlan plan, IProgress<MigrationProgress>? progress = null,
        CancellationToken cancellationToken = default) =>
        Select(plan.Request).VerifyPlanAsync(plan, progress, cancellationToken);

    public static int ValidateResources(MigrationRequest request)
    {
        if (request.BufferMiB is < 1 or > 256)
            throw new ArgumentOutOfRangeException(nameof(request), "Buffer must be between 1 and 256 MiB.");
        if (request.ParallelTransfers is < 1 or > 16)
            throw new ArgumentOutOfRangeException(nameof(request), "Parallel transfers must be between 1 and 16.");
        if (request.MemoryBudgetMiB < request.BufferMiB || request.MemoryBudgetMiB > 4096)
            throw new ArgumentOutOfRangeException(nameof(request), "Memory budget must cover at least one buffer and be at most 4096 MiB.");
        if (request.BandwidthLimitMiB is < 0 or > 10240 || request.ApiRequestsPerSecond is < 0 or > 100)
            throw new ArgumentOutOfRangeException(nameof(request), "Bandwidth cap must be 0–10240 MiB/s and API cap 0–100 requests/s. Zero disables the cap.");
        var hasStagingDir = !string.IsNullOrWhiteSpace(request.StagingDirectory);
        if (hasStagingDir || request.StagingBudgetMiB != 0)
        {
            if (request.ZeroLocalFileCopies)
                throw new NotSupportedException("Temporary disk staging cannot be enabled when Zero Local File Copies is active.");
            if (!hasStagingDir)
                throw new ArgumentException("Choose an explicit temporary staging directory when setting a disk-staging budget.", nameof(request));
            if (request.StagingBudgetMiB is < 1 or > 1048576)
                throw new ArgumentOutOfRangeException(nameof(request), "Temporary disk-staging budget must be between 1 and 1048576 MiB.");
        }
        return Math.Min(request.ParallelTransfers, request.MemoryBudgetMiB / request.BufferMiB);
    }

    public static bool UsesDoubleBuffering(MigrationRequest request)
    {
        var parallel = ValidateResources(request);
        var direct = request.Engine is EnginePreference.Rclone or EnginePreference.DirectCloud ||
            (request.Engine != EnginePreference.Native && RemoteLocation.IsRemote(request.SourcePath) &&
                RemoteLocation.IsRemote(request.DestinationPath));
        return direct && 2L * request.BufferMiB * parallel <= request.MemoryBudgetMiB;
    }
}
