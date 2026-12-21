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

        // Whitespace can be part of a filename. Deduplicate only identical paths.
        var selection = selectedPaths?.Distinct(StringComparer.Ordinal).ToArray();
        if (selection is not null && selection.Any(path => directSource
            ? !RemoteLocation.ValidRelative(path)
            : string.IsNullOrWhiteSpace(path) || Path.IsPathRooted(path) ||
                path.Split('/', '\\').Any(part => part is "" or "." or "..")))
            throw new ArgumentException("Choose source-relative folders or files within the selected source.");

        if (!directSource && OperatingSystem.IsWindows())
        {
            // Win32 normalizes trailing spaces and dots in ordinary filesystem paths.
            // Refuse ambiguous components before the native planner can resolve a sibling.
            foreach (var path in new[] { source, destination }.Concat(selection ?? []))
                if (path.Split('/', '\\').Any(part => part is not ("." or "..") &&
                    (part.EndsWith(' ') || part.EndsWith('.'))))
                    throw new ArgumentException("Windows filesystem paths with trailing spaces or dots are ambiguous. Choose an exact supported path.");
        }

        var request = new MigrationRequest(source, destination, BufferMiB: 8, ZeroLocalFileCopies: zeroLocalCopies,
            Engine: EnginePreference.Automatic, Action: MigrationAction.Copy, ConflictPolicy: ConflictPolicy.VerifyOrFail,
            ParallelTransfers: 2, MemoryBudgetMiB: 64, SelectedRelativePaths: selection,
            BandwidthLimitMiB: bandwidthLimitMiB, ApiRequestsPerSecond: apiRequestsPerSecond);
        MigrationRouter.ValidateResources(request);
        return request;
    }
}
