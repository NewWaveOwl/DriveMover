using DriveMover.Domain;

namespace DriveMover.Application;

public static class EasyMigrationSetup
{
    // Easy mode uses the same reviewed plan and worker as Pro. Scope remains
    // limited to safe copy and conflict verification with fixed payload limits.
    public static MigrationRequest Create(string source, string destination, bool zeroLocalCopies,
        IReadOnlyList<string>? selectedPaths = null, int bandwidthLimitMiB = 0, int apiRequestsPerSecond = 0)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(source);
        ArgumentException.ThrowIfNullOrWhiteSpace(destination);
        source = source.Trim();
        destination = destination.Trim();
        var directSource = RemoteLocation.IsRemote(source);
        var directDestination = RemoteLocation.IsRemote(destination);
        if (directSource) source = RemoteLocation.Parse(source).ToString();
        if (directDestination) destination = RemoteLocation.Parse(destination).ToString();
        if (directSource != directDestination)
            throw new NotSupportedException("Select two cloud connections or two filesystem locations.");
        if (zeroLocalCopies && !directSource)
            throw new NotSupportedException("Zero Local File Copies requires two direct cloud connections.");
        if (selectedPaths is { Count: 0 })
            throw new ArgumentException("Choose at least one source folder or file, or choose all files.");

        var selection = selectedPaths?.Select(path => path.Trim()).Distinct(StringComparer.Ordinal).ToArray();
        if (selection is not null && selection.Any(path => directSource
            ? !RemoteLocation.ValidRelative(path)
            : string.IsNullOrWhiteSpace(path) || Path.IsPathRooted(path) ||
                path.Split('/', '\\').Any(part => part is "" or "." or "..")))
            throw new ArgumentException("Choose source-relative folders or files within the selected source.");

        var request = new MigrationRequest(source, destination, BufferMiB: 8, ZeroLocalFileCopies: zeroLocalCopies,
            Engine: EnginePreference.Automatic, Action: MigrationAction.Copy, ConflictPolicy: ConflictPolicy.VerifyOrFail,
            ParallelTransfers: 2, MemoryBudgetMiB: 64, SelectedRelativePaths: selection,
            BandwidthLimitMiB: bandwidthLimitMiB, ApiRequestsPerSecond: apiRequestsPerSecond);
        MigrationRouter.ValidateResources(request);
        return request;
    }
}
