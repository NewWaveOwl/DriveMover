using System.IO.Enumeration;
using DriveMover.Application;
using DriveMover.Domain;
using static DriveMover.Engines.Native.NativePathSafety;

namespace DriveMover.Engines.Native;

internal sealed class NativeMigrationPlanner
{
    public async Task<MigrationPlan> CreateAsync(MigrationRequest request, CancellationToken token, Action<MigrationInspectionProgress>? inspection = null)
    {
        if (request.ZeroLocalFileCopies)
            throw new NotSupportedException("The native filesystem engine cannot guarantee zero local file copies.");
        var parallel = MigrationRouter.ValidateResources(request);
        if (request.Engine is EnginePreference.Rclone or EnginePreference.DirectCloud)
            throw new NotSupportedException("The native engine cannot execute a direct cloud request.");
        if (!Enum.IsDefined(request.Action) || !Enum.IsDefined(request.ConflictPolicy))
            throw new ArgumentException("Unknown migration action or conflict policy.");
        var source = Normalize(request.SourcePath);
        var destination = Normalize(request.DestinationPath);
        CheckAncestors(source);
        CheckAncestors(destination);
        var sourceAttributes = RequireSafeExisting(source);
        if (!Directory.Exists(destination)) throw new DirectoryNotFoundException(destination);
        var sourceIsDirectory = sourceAttributes.HasFlag(FileAttributes.Directory);
        var canonicalSource = CanonicalOverlapPath(source);
        var canonicalDestination = CanonicalOverlapPath(destination);
        if (Equal(canonicalSource, canonicalDestination) ||
            (sourceIsDirectory && (IsWithin(canonicalDestination, canonicalSource) || IsWithin(canonicalSource, canonicalDestination))) ||
            (!sourceIsDirectory && Equal(canonicalSource, Path.Combine(canonicalDestination, Path.GetFileName(canonicalSource)))))
            throw new IOException("Source and destination must not overlap.");

        string? normalizedStaging = null;
        if (!string.IsNullOrWhiteSpace(request.StagingDirectory))
        {
            normalizedStaging = DiskStagingWorkspace.ValidateAndNormalizeRoot(
                request.StagingDirectory, canonicalSource, canonicalDestination, sourceIsDirectory);
        }

        request = request with { SourcePath = source, DestinationPath = destination, StagingDirectory = normalizedStaging };
        var filter = new SelectionFilter(request.Filter);
        var selection = NormalizeSelection(request.SelectedRelativePaths, source, sourceIsDirectory);
        request = request with { SelectedRelativePaths = selection };
        var directories = new List<string>();
        var sources = new List<PlannedFile>();
        var issues = new List<PlanIssue>();
        var skipped = 0;

        void ScanEntry(string path, string relative, FileAttributes attributes)
        {
            if (IsUnsupported(attributes))
                throw new NotSupportedException("Link, junction, offline placeholder or device.");
            var info = new FileInfo(path);
            if (!info.Exists) throw new IOException("File disappeared while scanning.");
            if (!filter.AcceptsFile(relative, info.Length)) { skipped++; return; }
            // Open without reading to check that the selected file is accessible.
            using (OpenRead(path)) { }
            sources.Add(new PlannedFile(relative, path, Path.Combine(destination, relative),
                info.Length, info.LastWriteTimeUtc, FileDisposition.Copy));
        }

        var scanned = 0;
        inspection?.Invoke(new(MigrationInspectionStage.ListingSource, scanned));
        if (!sourceIsDirectory)
        {
            ScanEntry(source, Path.GetFileName(source), sourceAttributes);
            scanned++;
        }
        else
        {
            var pending = new Stack<string>();
            pending.Push(source);
            while (pending.TryPop(out var directory))
            {
                token.ThrowIfCancellationRequested();
                string[] entries;
                try
                {
                    CheckAncestors(directory);
                    entries = Directory.GetFileSystemEntries(directory);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
                {
                    issues.Add(new PlanIssue(Path.GetRelativePath(source, directory), ex.Message));
                    continue;
                }
                foreach (var path in entries.OrderBy(path => path, Comparer))
                {
                    token.ThrowIfCancellationRequested();
                    inspection?.Invoke(new(MigrationInspectionStage.ListingSource, scanned++));
                    var relative = Path.GetRelativePath(source, path);
                    if (!IntersectsSelection(relative, selection) || filter.IsExcluded(relative))
                    {
                        skipped++;
                        continue;
                    }
                    try
                    {
                        var attributes = RequireSafeExisting(path);
                        if (attributes.HasFlag(FileAttributes.Directory))
                        {
                            directories.Add(Path.Combine(destination, relative));
                            pending.Push(path);
                        }
                        else if (IsSelected(relative, selection))
                        {
                            ScanEntry(path, relative, attributes);
                        }
                        else skipped++;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
                    {
                        issues.Add(new PlanIssue(relative, ex.Message));
                    }
                }
            }
        }
        inspection?.Invoke(new(MigrationInspectionStage.ListingSource, scanned));

        var checkedEntries = 0;
        var checkTotal = directories.Count + sources.Count;
        foreach (var directory in directories)
        {
            token.ThrowIfCancellationRequested();
            inspection?.Invoke(new(MigrationInspectionStage.CheckingEntries, checkedEntries++, checkTotal));
            try
            {
                CheckAncestors(directory);
                var attributes = TryAttributes(directory);
                if (attributes.HasValue && !attributes.Value.HasFlag(FileAttributes.Directory))
                    throw new IOException("A destination file conflicts with a source folder.");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                issues.Add(new PlanIssue(Path.GetRelativePath(destination, directory), ex.Message));
            }
        }

        var reserved = new HashSet<string>(directories.Concat(sources.Select(file => file.DestinationPath)), Comparer);
        var files = new List<PlannedFile>();
        foreach (var original in sources.OrderBy(file => file.RelativePath, Comparer))
        {
            token.ThrowIfCancellationRequested();
            inspection?.Invoke(new(MigrationInspectionStage.CheckingEntries, checkedEntries++, checkTotal));
            try
            {
                CheckAncestors(original.DestinationPath);
                files.Add(await ResolveConflictAsync(original, request.ConflictPolicy, reserved, token).ConfigureAwait(false));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                issues.Add(new PlanIssue(original.RelativePath, ex.Message));
                files.Add(original with { Disposition = FileDisposition.Conflict });
            }
        }
        inspection?.Invoke(new(MigrationInspectionStage.CheckingEntries, checkedEntries, checkTotal));

        var available = AvailableBytes(destination);
        var transferBytes = files.Where(file => file.Disposition != FileDisposition.Identical).Sum(file => file.Length);
        if (available.HasValue && transferBytes > available.Value)
            issues.Add(new PlanIssue(destination, "Insufficient destination filesystem capacity for the planned copy."));
        if (!available.HasValue)
            issues.Add(new PlanIssue(destination, "Destination free space is unavailable; capacity will be enforced by the filesystem.", false));
        if (normalizedStaging is not null)
        {
            var stagingBudgetBytes = request.StagingBudgetMiB * 1048576L;
            foreach (var oversized in files.Where(file => file.Disposition != FileDisposition.Identical && file.Length > stagingBudgetBytes))
                issues.Add(new PlanIssue(oversized.RelativePath, $"File size exceeds the configured {request.StagingBudgetMiB} MiB temporary disk-staging budget."));
            var stagingFree = AvailableBytes(normalizedStaging);
            if (stagingFree.HasValue && Math.Min(transferBytes, stagingBudgetBytes) > stagingFree.Value)
                issues.Add(new PlanIssue(normalizedStaging, "Insufficient free space on the selected temporary disk-staging volume."));
            issues.Add(new PlanIssue(normalizedStaging, $"Temporary disk staging enabled (budget {request.StagingBudgetMiB} MiB; staged files are verified and removed automatically).", false));
        }
        issues.Add(new PlanIssue(destination, "Free space is filesystem-reported. Mounted cloud upload completion and cloud quota are not independently confirmed.", false));
        if (files.Count == 0 && directories.Count == 0)
            issues.Add(new PlanIssue(source, "The selection contains no eligible entries.", false));

        return new MigrationPlan(request, files, directories.OrderBy(path => path.Length).ToArray(),
            issues, skipped, available, parallel, SourceListingEntries: scanned);
    }

    private static async Task<PlannedFile> ResolveConflictAsync(PlannedFile file, ConflictPolicy policy,
        HashSet<string> reserved, CancellationToken token)
    {
        var attributes = TryAttributes(file.DestinationPath);
        if (!attributes.HasValue) return file;
        if (attributes.Value.HasFlag(FileAttributes.Directory))
            return file with { Disposition = FileDisposition.Conflict };
        RequireSafeExisting(file.DestinationPath);
        var destinationHash = await HashAsync(file.DestinationPath, token).ConfigureAwait(false);
        var sourceHash = await HashAsync(file.SourcePath, token).ConfigureAwait(false);
        CheckSource(file);
        if (destinationHash == sourceHash)
            return file with { Disposition = FileDisposition.Identical, DestinationHash = destinationHash };
        if (policy == ConflictPolicy.ReplaceApproved)
            return file with { Disposition = FileDisposition.Replace, DestinationHash = destinationHash };
        if (policy != ConflictPolicy.KeepBoth)
            return file with { Disposition = FileDisposition.Conflict, DestinationHash = destinationHash };

        var directory = Path.GetDirectoryName(file.DestinationPath)!;
        var name = Path.GetFileNameWithoutExtension(file.DestinationPath);
        var extension = Path.GetExtension(file.DestinationPath);
        for (var number = 1; number < int.MaxValue; number++)
        {
            token.ThrowIfCancellationRequested();
            var candidate = Path.Combine(directory, $"{name} ({number}){extension}");
            if (reserved.Contains(candidate)) continue;
            var existing = TryAttributes(candidate);
            if (!existing.HasValue)
            {
                reserved.Add(candidate);
                return file with { DestinationPath = candidate, Disposition = FileDisposition.Rename };
            }
            if (IsUnsupported(existing.Value) || existing.Value.HasFlag(FileAttributes.Directory)) continue;
            if (new FileInfo(candidate).Length == file.Length &&
                await HashAsync(candidate, token).ConfigureAwait(false) == sourceHash)
            {
                reserved.Add(candidate);
                return file with { DestinationPath = candidate, Disposition = FileDisposition.Identical, DestinationHash = sourceHash };
            }
        }
        throw new IOException("No unused destination filename is available.");
    }

    private static string[] NormalizeSelection(IReadOnlyList<string>? selection, string source, bool directory)
    {
        if (selection is null || selection.Count == 0) return [];
        if (!directory) throw new ArgumentException("Relative selection requires a source folder.");
        return selection.Select(relative =>
        {
            if (Path.IsPathRooted(relative)) throw new ArgumentException("Selection must be relative to the source.");
            var path = Normalize(Path.Combine(source, relative));
            if (!IsWithin(path, source)) throw new ArgumentException("Selection is outside the source folder.");
            RequireSafeExisting(path);
            return Path.GetRelativePath(source, path);
        }).Distinct(Comparer).ToArray();
    }

    private static bool IsSelected(string relative, string[] selection) =>
        selection.Length == 0 || selection.Any(value => Equal(relative, value) || IsWithin(relative, value));

    private static bool IntersectsSelection(string relative, string[] selection) =>
        IsSelected(relative, selection) || selection.Any(value => IsWithin(value, relative));

    private static long? AvailableBytes(string destination)
    {
        try
        {
            var drive = DriveInfo.GetDrives().Where(item =>
                Equal(Normalize(item.RootDirectory.FullName), destination) ||
                IsWithin(destination, Normalize(item.RootDirectory.FullName)))
                .OrderByDescending(item => item.RootDirectory.FullName.Length).FirstOrDefault();
            return drive?.IsReady == true ? drive.AvailableFreeSpace : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        { return null; }
    }

    private sealed class SelectionFilter
    {
        private readonly MigrationFilter _filter;
        private readonly string[] _include, _exclude, _extensions;

        public SelectionFilter(MigrationFilter? filter)
        {
            _filter = filter ?? new MigrationFilter();
            if (_filter.MinimumBytes < 0 || _filter.MaximumBytes < 0 || _filter.MinimumBytes > _filter.MaximumBytes)
                throw new ArgumentException("Invalid file-size filter.");
            _include = Split(_filter.Include);
            _exclude = Split(_filter.Exclude);
            _extensions = Split(_filter.Extensions).Select(value => value.TrimStart('.')).ToArray();
        }

        public bool IsExcluded(string path) => _exclude.Any(pattern => Matches(pattern, path));

        public bool AcceptsFile(string path, long bytes) =>
            !IsExcluded(path) &&
            (_include.Length == 0 || _include.Any(pattern => Matches(pattern, path))) &&
            (_extensions.Length == 0 || _extensions.Any(ext => string.Equals(ext,
                Path.GetExtension(path).TrimStart('.'), StringComparison.OrdinalIgnoreCase))) &&
            (!_filter.MinimumBytes.HasValue || bytes >= _filter.MinimumBytes) &&
            (!_filter.MaximumBytes.HasValue || bytes <= _filter.MaximumBytes);

        private static string[] Split(string text) => text.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        private static bool Matches(string pattern, string path)
        {
            pattern = pattern.Replace('\\', '/');
            path = path.Replace('\\', '/');
            if (!pattern.Contains('/')) path = Path.GetFileName(path);
            return FileSystemName.MatchesSimpleExpression(pattern, path, OperatingSystem.IsWindows());
        }
    }
}
