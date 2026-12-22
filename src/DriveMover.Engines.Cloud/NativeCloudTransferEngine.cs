using System.Diagnostics;
using System.IO.Enumeration;
using DriveMover.Application;
using DriveMover.Domain;

namespace DriveMover.Engines.Cloud;

/// <summary>
/// Pure .NET direct cloud-to-cloud transfer engine implementing reviewed preflight planning,
/// revalidation before execution, create-only publication, identical-file retry skipping,
/// and independent post-copy remote checksum and folder verification.
/// </summary>
public sealed class NativeCloudTransferEngine : ITransferEngine
{
    private readonly NativeCloudTransport _transport;

    public NativeCloudTransferEngine(NativeCloudTransport transport)
    {
        ArgumentNullException.ThrowIfNull(transport);
        _transport = transport;
    }

    public NativeCloudTransferEngine(
        ICloudAuthSource authSource,
        IEnumerable<ICloudProviderAdapter>? adapters = null,
        BoundedBufferPool? bufferPool = null)
        : this(new NativeCloudTransport(authSource, adapters, bufferPool))
    {
    }

    public EnginePreference Kind => EnginePreference.DirectCloud;
    public bool SupportsZeroLocalFileCopies => true;
    public NativeCloudTransport Transport => _transport;

    public async Task<MigrationPlan> PlanAsync(MigrationRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        using var lease = _transport.AuthSource.AcquireLease();
        using var limits = TransferLimits.Begin(request);
        return await CreatePlanAsync(request, cancellationToken);
    }

    public async Task<MigrationPlan> PlanBoundAsync(
        MigrationRequest request,
        string sourceBinding,
        string destinationBinding,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceBinding);
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationBinding);
        using var lease = _transport.AuthSource.AcquireLease();
        using var limits = TransferLimits.Begin(request);
        return await CreatePlanAsync(request, cancellationToken, sourceBinding, destinationBinding);
    }

    public async Task<MigrationResult> CopyAsync(
        MigrationRequest request,
        IProgress<MigrationProgress>? progress = null,
        CancellationToken cancellationToken = default) =>
        await ExecutePlanAsync(await PlanAsync(request, cancellationToken), progress, cancellationToken);

    public async Task<MigrationResult> ExecutePlanAsync(
        MigrationPlan plan,
        IProgress<MigrationProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(plan);
        using var limits = TransferLimits.Begin(plan.Request);
        var total = plan.TotalBytes;
        progress?.Report(new(MigrationPhase.Scanning, total, 0, plan.Files.Count, 0));

        using var lease = _transport.AuthSource.AcquireLease();
        if (!plan.CanStart)
            throw new IOException("Resolve migration plan conflicts before starting.");
        if (string.IsNullOrWhiteSpace(plan.SourceAccountBinding) || string.IsNullOrWhiteSpace(plan.DestinationAccountBinding))
            throw new IOException("The reviewed plan must bind both cloud accounts. Review a new migration plan.");
        if (plan.ConnectionRevision != _transport.AuthSource.Revision())
            throw new IOException("Cloud connections changed since review. Review a new migration plan.");

        var fresh = await CreatePlanAsync(
            plan.Request,
            cancellationToken,
            plan.SourceAccountBinding,
            plan.DestinationAccountBinding,
            inspection => progress?.Report(new(MigrationPhase.Scanning, total, 0, plan.Files.Count, 0, Inspection: inspection with
            {
                EstimatedTotal = inspection.Stage switch
                {
                    MigrationInspectionStage.ListingSource => plan.ReviewedSourceEntries,
                    MigrationInspectionStage.ListingDestination => plan.DestinationListingEntries,
                    _ => null
                }
            })));

        if (fresh.SourceAccountBinding != plan.SourceAccountBinding ||
            fresh.DestinationAccountBinding != plan.DestinationAccountBinding)
            throw new IOException("Source or destination account or root changed since review. Review a new migration plan.");

        if (!fresh.CanStart ||
            !fresh.DestinationDirectories.SequenceEqual(plan.DestinationDirectories) ||
            fresh.Files.Count != plan.Files.Count ||
            fresh.Files.Zip(plan.Files).Any(pair =>
                !SameSnapshot(pair.First, pair.Second) ||
                (pair.Second.Disposition == FileDisposition.Identical && pair.First.Disposition != FileDisposition.Identical)))
            throw new IOException("Remote selection or destination changed since review. Review a new migration plan.");

        var source = RemoteLocation.Parse(fresh.Request.SourcePath);
        var destination = RemoteLocation.Parse(fresh.Request.DestinationPath);
        var pending = fresh.Files.Where(file => file.Disposition == FileDisposition.Copy).ToArray();
        var alreadyVerifiedBytes = fresh.Files.Where(file => file.Disposition == FileDisposition.Identical).Sum(file => file.Length);
        var identicalFiles = fresh.IdenticalFiles;

        long copied = 0;
        var published = 0;
        var retries = 0;
        DateTimeOffset? retryAt = null;

        void Report(MigrationPhase phase, long bytes, int verified = 0, MigrationInspectionProgress? inspection = null) =>
            progress?.Report(new(
                phase,
                total,
                bytes,
                plan.Files.Count,
                verified,
                ActualBytesCopied: copied,
                VerifiedBytes: alreadyVerifiedBytes,
                SentBytes: TransferLimits.Sent,
                RetryAt: retryAt,
                RetryCount: retries,
                ThrottleWaits: TransferLimits.Waits,
                Inspection: inspection,
                PublishedFiles: published,
                SourceStorageRestricted: TransferLimits.SourceStorageRestricted,
                ApiWaitSeconds: TransferLimits.ApiWaitSeconds));

        var foldersPrepared = 0;
        var folderTotal = fresh.DestinationDirectories.Count + 1;
        var folderProgressLock = new object();
        void ReportFolders() => Report(
            MigrationPhase.Scanning,
            alreadyVerifiedBytes,
            identicalFiles,
            new(MigrationInspectionStage.PreparingFolders, foldersPrepared, folderTotal));

        ReportFolders();
        var destinationFolders = new[] { destination.Folder }
            .Concat(fresh.DestinationDirectories
                .OrderBy(path => path.Length)
                .Select(path => RemoteLocation.Parse(path).Folder))
            .ToArray();

        var doubleBuffered = MigrationRouter.UsesDoubleBuffering(fresh.Request);
        var progressLock = new object();
        var fileProgressByPath = new Dictionary<string, long>(StringComparer.Ordinal);
        var copyingPhaseReported = false;

        void EnsureCopyingPhaseReported()
        {
            if (copyingPhaseReported) return;
            copyingPhaseReported = true;
            Report(MigrationPhase.Copying, alreadyVerifiedBytes, identicalFiles);
        }

        try
        {
            await _transport.ExecuteBatchAsync(
                fresh.Request,
                source.Name,
                plan.SourceAccountBinding!,
                destination.Name,
                plan.DestinationAccountBinding!,
                destinationFolders,
                pending,
                fresh.EffectiveParallelTransfers,
                doubleBuffered,
                onFolderPrepared: () =>
                {
                    lock (folderProgressLock)
                    {
                        foldersPrepared++;
                        ReportFolders();
                        if (foldersPrepared == folderTotal)
                        {
                            lock (progressLock)
                            {
                                EnsureCopyingPhaseReported();
                            }
                        }
                    }
                },
                onFileProgress: (file, bytes) =>
                {
                    lock (progressLock)
                    {
                        EnsureCopyingPhaseReported();
                        fileProgressByPath.TryGetValue(file.RelativePath, out var prior);
                        var latest = Math.Clamp(bytes, prior, file.Length);
                        copied += latest - prior;
                        fileProgressByPath[file.RelativePath] = latest;
                        retryAt = null;
                        Report(MigrationPhase.Copying, Math.Min(total, alreadyVerifiedBytes + copied), identicalFiles);
                    }
                },
                onRetry: () =>
                {
                    lock (progressLock)
                    {
                        EnsureCopyingPhaseReported();
                        retries++;
                        retryAt = TransferLimits.RetryAt;
                        Report(MigrationPhase.Retrying, Math.Min(total, alreadyVerifiedBytes + copied), identicalFiles);
                    }
                },
                onFilePublished: file =>
                {
                    lock (progressLock)
                    {
                        EnsureCopyingPhaseReported();
                        published++;
                        fileProgressByPath.TryGetValue(file.RelativePath, out var prior);
                        var latest = Math.Clamp(file.Length, prior, file.Length);
                        copied += latest - prior;
                        fileProgressByPath[file.RelativePath] = latest;
                        retryAt = null;
                        Report(MigrationPhase.Copying, Math.Min(total, alreadyVerifiedBytes + copied), identicalFiles);
                    }
                },
                cancellationToken);

            lock (progressLock)
            {
                EnsureCopyingPhaseReported();
            }
        }
        catch (Exception ex) when (cancellationToken.IsCancellationRequested)
        {
            var stages = TransferLimits.PossibleRecoveryObjects;
            var message = stages.Length == 0
                ? "Cloud upload interrupted. Confirm the destination on retry."
                : "Cloud staging objects may remain: " + string.Join(", ", stages);
            throw new OperationCanceledException(message, ex, cancellationToken);
        }

        return await VerifyRemoteAsync(fresh, progress, copied, cancellationToken, TransferLimits.Sent, retries);
    }

    public async Task<MigrationResult> VerifyPlanAsync(
        MigrationPlan plan,
        IProgress<MigrationProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(plan);
        using var lease = _transport.AuthSource.AcquireLease();
        using var limits = TransferLimits.Begin(plan.Request);
        if (string.IsNullOrWhiteSpace(plan.SourceAccountBinding) ||
            string.IsNullOrWhiteSpace(plan.DestinationAccountBinding) ||
            plan.ConnectionRevision != _transport.AuthSource.Revision())
            throw new IOException("Cloud connections changed since review. Review a new migration plan.");

        return await VerifyRemoteAsync(plan, progress, copied: 0, cancellationToken);
    }

    private async Task<MigrationPlan> CreatePlanAsync(
        MigrationRequest request,
        CancellationToken cancellationToken,
        string? expectedSourceBinding = null,
        string? expectedDestinationBinding = null,
        Action<MigrationInspectionProgress>? inspection = null)
    {
        var parallel = MigrationRouter.ValidateResources(request);
        var source = RemoteLocation.Parse(request.SourcePath);
        var destination = RemoteLocation.Parse(request.DestinationPath);

        if (request.Action != MigrationAction.Copy || request.ConflictPolicy != ConflictPolicy.VerifyOrFail)
            throw new NotSupportedException("Direct cloud migration supports copy with VerifyOrFail conflict protection.");

        var from = await _transport.AuthSource.GetEndpointAsync(source.Name, cancellationToken);
        var to = await _transport.AuthSource.GetEndpointAsync(destination.Name, cancellationToken);
        if (from.Provider == to.Provider)
            throw new NotSupportedException("Choose different cloud providers for this direct migration.");
        if (to.Provider == "drive" && to.Scope == "drive.readonly")
            throw new IOException("Google Drive destination requires write authorization.");

        var (_, sourceAccount) = await _transport.BindAccountAsync(from.Name, expectedSourceBinding, cancellationToken);
        if (sourceAccount.StorageRestricted)
            TransferLimits.SourceStorageRestricted = true;

        var (_, destinationAccount) = await _transport.BindAccountAsync(to.Name, expectedDestinationBinding, cancellationToken);

        var listingStart = Stopwatch.GetTimestamp();
        var sourceEntries = await _transport.ListRecursiveAsync(
            from.Name,
            sourceAccount.AccountBinding,
            source.Folder,
            allowMissingRoot: false,
            count => inspection?.Invoke(new(MigrationInspectionStage.ListingSource, count)),
            cancellationToken);

        if (Stopwatch.GetElapsedTime(listingStart) >= TimeSpan.FromMinutes(1))
            (_, destinationAccount) = await _transport.BindAccountAsync(to.Name, destinationAccount.AccountBinding, cancellationToken);

        var destinationEntries = await _transport.ListRecursiveAsync(
            to.Name,
            destinationAccount.AccountBinding,
            destination.Folder,
            allowMissingRoot: true,
            count => inspection?.Invoke(new(MigrationInspectionStage.ListingDestination, count)),
            cancellationToken);

        var filter = request.Filter ?? new();
        if (filter.MinimumBytes < 0 || filter.MaximumBytes < 0 || filter.MinimumBytes > filter.MaximumBytes)
            throw new ArgumentException("Invalid file-size filter.");

        var selection = request.SelectedRelativePaths ?? [];
        if (selection.Any(path => !RemoteLocation.ValidRelative(path) || !sourceEntries.ContainsKey(path)))
            throw new ArgumentException("A selected remote path is invalid or missing.");

        var files = new List<PlannedFile>();
        var directories = new List<string>();
        var issues = new List<PlanIssue>();
        var skipped = 0;
        var missingDirectories = 0;

        if (!CloudPathSafety.CanPublishPath(destination.Folder))
            issues.Add(new(destination.ToString(), "Destination path uses provider-specific filename encoding that cannot be published safely."));

        var compared = 0;
        foreach (var entry in sourceEntries.Values.OrderBy(e => e.RelativePath, StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            inspection?.Invoke(new(MigrationInspectionStage.CheckingEntries, compared++, sourceEntries.Count));

            var segments = entry.RelativePath.Split('/');
            var selected = selection.Count == 0 ||
                selection.Any(value => Under(entry.RelativePath, value) || (entry.IsDirectory && Under(value, entry.RelativePath)));
            var excluded = segments
                .Select((_, index) => string.Join('/', segments.Take(index + 1)))
                .Any(prefix => Matches(filter.Exclude, prefix));
            if (!selected || excluded)
            {
                skipped++;
                continue;
            }

            destinationEntries.TryGetValue(entry.RelativePath, out var existing);
            if (entry.IsDirectory)
            {
                if (!CloudPathSafety.CanPublishPath(entry.RelativePath))
                    issues.Add(new(entry.RelativePath, "Provider-specific folder name encoding requires a separate migration."));
                if (existing is { IsDirectory: false })
                    issues.Add(new(entry.RelativePath, "A destination file conflicts with a source folder."));
                if (existing is null)
                    missingDirectories++;
                directories.Add(destination.Child(entry.RelativePath).ToString());
                continue;
            }

            if ((!string.IsNullOrWhiteSpace(filter.Include) && !Matches(filter.Include, entry.RelativePath)) ||
                (!string.IsNullOrWhiteSpace(filter.Extensions) &&
                 !Split(filter.Extensions).Any(ext =>
                     ext.TrimStart('.').Equals(Path.GetExtension(entry.RelativePath).TrimStart('.'), StringComparison.OrdinalIgnoreCase))))
            {
                skipped++;
                continue;
            }

            if (entry.IsNativeDocument ||
                entry.Size < 0 ||
                (entry.MimeType?.StartsWith("application/vnd.google-apps.", StringComparison.Ordinal) ?? false))
            {
                issues.Add(new(entry.RelativePath, "Provider-native document or unknown size requires a separate export strategy."));
                continue;
            }

            if (entry.Size < filter.MinimumBytes || entry.Size > filter.MaximumBytes)
            {
                skipped++;
                continue;
            }

            if (!CloudPathSafety.CanPublishPath(entry.RelativePath))
            {
                issues.Add(new(entry.RelativePath, "Provider-specific filename encoding requires a separate migration."));
                continue;
            }

            var common = CloudPathSafety.CommonHash(entry.Hashes, existing?.Hashes);
            var disposition = existing is null
                ? FileDisposition.Copy
                : !existing.IsDirectory && existing.Size == entry.Size && !string.IsNullOrEmpty(common)
                    ? FileDisposition.Identical
                    : FileDisposition.Conflict;

            if (disposition == FileDisposition.Conflict)
                issues.Add(new(entry.RelativePath, "Destination exists and could not be established as identical."));

            files.Add(new(
                entry.RelativePath,
                source.Child(entry.RelativePath).ToString(),
                destination.Child(entry.RelativePath).ToString(),
                entry.Size,
                entry.ModifiedUtc.ToUniversalTime(),
                disposition,
                common,
                entry.Hashes)
            {
                SourceObjectId = from.Provider == "drive" ? entry.ObjectId : null
            });
        }

        inspection?.Invoke(new(MigrationInspectionStage.CheckingEntries, compared, sourceEntries.Count));

        // Re-verify both accounts after recursive listing and read latest destination quota.
        _ = await _transport.BindAccountAsync(from.Name, sourceAccount.AccountBinding, cancellationToken);
        (_, destinationAccount) = await _transport.BindAccountAsync(to.Name, destinationAccount.AccountBinding, cancellationToken);

        var capacity = destinationAccount.FreeBytes;
        if (capacity < files.Where(file => file.Disposition == FileDisposition.Copy).Sum(file => file.Length))
            issues.Add(new(destination.ToString(), "Insufficient reported destination cloud capacity."));
        if (capacity is null)
            issues.Add(new(destination.ToString(), "Provider capacity is unknown.", IsBlocking: false));

        issues.Add(new(
            destination.ToString(),
            "Direct cloud route uses memory buffers. OS paging and provider-side processing are outside DriveMover's control.",
            IsBlocking: false));

        return new(
            request with { SourcePath = source.ToString(), DestinationPath = destination.ToString(), Engine = Kind },
            files,
            directories,
            issues,
            skipped,
            capacity,
            parallel,
            _transport.AuthSource.Revision(),
            destinationAccount.AccountBinding,
            sourceAccount.AccountBinding,
            sourceEntries.Count,
            destinationEntries.Count,
            destinationEntries.Count + missingDirectories + files.Count(file => file.Disposition == FileDisposition.Copy));
    }

    private async Task<MigrationResult> VerifyRemoteAsync(
        MigrationPlan plan,
        IProgress<MigrationProgress>? progress,
        long copied,
        CancellationToken cancellationToken,
        long sent = 0,
        int retries = 0)
    {
        var total = plan.TotalBytes;
        var source = RemoteLocation.Parse(plan.Request.SourcePath);
        var destination = RemoteLocation.Parse(plan.Request.DestinationPath);

        void Report(MigrationPhase phase, long bytes, int verified = 0, MigrationInspectionProgress? inspection = null) =>
            progress?.Report(new(
                phase,
                total,
                bytes,
                plan.Files.Count,
                verified,
                ActualBytesCopied: copied,
                VerifiedBytes: bytes,
                SentBytes: sent,
                RetryCount: retries,
                ThrottleWaits: TransferLimits.Waits,
                Inspection: inspection,
                ApiWaitSeconds: TransferLimits.ApiWaitSeconds));

        Report(MigrationPhase.Verifying, 0);

        Dictionary<string, CloudRemoteEntry> afterSource;
        Dictionary<string, CloudRemoteEntry> afterDestination;
        try
        {
            _ = await _transport.BindAccountAsync(source.Name, plan.SourceAccountBinding!, cancellationToken);
            _ = await _transport.BindAccountAsync(destination.Name, plan.DestinationAccountBinding!, cancellationToken);

            var listingStart = Stopwatch.GetTimestamp();
            afterSource = await _transport.ListRecursiveAsync(
                source.Name,
                plan.SourceAccountBinding!,
                source.Folder,
                allowMissingRoot: false,
                count => Report(
                    MigrationPhase.Verifying,
                    0,
                    inspection: new(MigrationInspectionStage.ListingSource, count, EstimatedTotal: plan.ReviewedSourceEntries)),
                cancellationToken);

            if (Stopwatch.GetElapsedTime(listingStart) >= TimeSpan.FromMinutes(1))
                _ = await _transport.BindAccountAsync(destination.Name, plan.DestinationAccountBinding!, cancellationToken);

            try
            {
                afterDestination = await _transport.ListRecursiveAsync(
                    destination.Name,
                    plan.DestinationAccountBinding!,
                    destination.Folder,
                    allowMissingRoot: false,
                    count => Report(
                        MigrationPhase.Verifying,
                        0,
                        inspection: new(MigrationInspectionStage.ListingDestination, count, EstimatedTotal: plan.ProjectedDestinationListingEntries)),
                    cancellationToken);
            }
            catch (CloudTransportException ex) when (ex.Failure == CloudFailureKind.Missing)
            {
                Report(MigrationPhase.Unverified, 0);
                return new(
                    0,
                    0,
                    plan.Request,
                    BytesCopied: copied,
                    VerificationIssues: [new(destination.ToString(), "The reviewed destination root is missing.")],
                    ProviderVerified: true);
            }

            _ = await _transport.BindAccountAsync(source.Name, plan.SourceAccountBinding!, cancellationToken);
            _ = await _transport.BindAccountAsync(destination.Name, plan.DestinationAccountBinding!, cancellationToken);
        }
        catch (DuplicateCloudPathException ex)
        {
            Report(MigrationPhase.Unverified, 0);
            return new(
                0,
                0,
                plan.Request,
                BytesCopied: copied,
                VerificationIssues: [new(ex.RelativePath, "Duplicate provider paths prevent verification. Both objects were preserved.")],
                ProviderVerified: true);
        }

        var issues = new List<PlanIssue>();
        var verified = 0;
        long verifiedBytes = 0;
        var checkedFiles = 0;

        foreach (var file in plan.Files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Report(MigrationPhase.Verifying, verifiedBytes, verified, new(MigrationInspectionStage.VerifyingFiles, checkedFiles++, plan.Files.Count));

            if (!RemoteLocation.ValidRelative(file.RelativePath) ||
                source.Child(file.RelativePath).ToString() != file.SourcePath ||
                destination.Child(file.RelativePath).ToString() != file.DestinationPath)
            {
                issues.Add(new(file.RelativePath, "File is outside the reviewed cloud scope."));
                continue;
            }

            afterSource.TryGetValue(file.RelativePath, out var original);
            afterDestination.TryGetValue(file.RelativePath, out var target);

            if (original is null ||
                original.IsDirectory ||
                original.Size != file.Length ||
                original.ModifiedUtc.ToUniversalTime() != file.ModifiedUtc.ToUniversalTime() ||
                (file.SourceHashes is { Count: > 0 } && string.IsNullOrEmpty(CloudPathSafety.CommonHash(file.SourceHashes, original.Hashes))) ||
                target is null ||
                target.IsDirectory ||
                target.Size != file.Length)
            {
                issues.Add(new(file.RelativePath, "Source changed or destination size could not be verified."));
            }
            else if (string.IsNullOrEmpty(CloudPathSafety.CommonHash(file.SourceHashes, target.Hashes)))
            {
                issues.Add(new(file.RelativePath, "No matching common provider hash. File is unverified."));
            }
            else
            {
                verified++;
                verifiedBytes += file.Length;
            }
        }

        Report(MigrationPhase.Verifying, verifiedBytes, verified, new(MigrationInspectionStage.VerifyingFiles, checkedFiles, plan.Files.Count));

        var checkedFolders = 0;
        foreach (var folder in plan.DestinationDirectories)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Report(MigrationPhase.Verifying, verifiedBytes, verified, new(MigrationInspectionStage.VerifyingFolders, checkedFolders++, plan.DestinationDirectories.Count));

            var parsed = RemoteLocation.Parse(folder);
            if (parsed.Name != destination.Name ||
                (destination.Folder.Length > 0 && !parsed.Folder.StartsWith(destination.Folder + "/", StringComparison.Ordinal)))
            {
                issues.Add(new(folder, "Destination folder is outside the reviewed scope."));
                continue;
            }

            var relative = parsed.Folder[(destination.Folder.Length == 0 ? 0 : destination.Folder.Length + 1)..];
            if (!afterDestination.TryGetValue(relative, out var target) || !target.IsDirectory)
                issues.Add(new(relative, "Destination folder was not verified."));
        }

        if (plan.DestinationDirectories.Count > 0)
            Report(MigrationPhase.Verifying, verifiedBytes, verified, new(MigrationInspectionStage.VerifyingFolders, checkedFolders, plan.DestinationDirectories.Count));

        Report(issues.Count == 0 ? MigrationPhase.Completed : MigrationPhase.Unverified, verifiedBytes, verified);
        return new(verified, verifiedBytes, plan.Request, BytesCopied: copied, VerificationIssues: issues, ProviderVerified: true);
    }

    private static bool Under(string path, string root) =>
        path == root || path.StartsWith(root + "/", StringComparison.Ordinal);

    private static bool SameSnapshot(PlannedFile a, PlannedFile b) =>
        a.RelativePath == b.RelativePath &&
        a.SourcePath == b.SourcePath &&
        a.DestinationPath == b.DestinationPath &&
        a.Length == b.Length &&
        a.ModifiedUtc.ToUniversalTime() == b.ModifiedUtc.ToUniversalTime() &&
        CloudPathSafety.CommonHash(a.SourceHashes, b.SourceHashes) != "";

    private static string[] Split(string text) =>
        text.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

    private static bool Matches(string patterns, string path) =>
        Split(patterns).Any(pattern =>
            FileSystemName.MatchesSimpleExpression(pattern, pattern.Contains('/') ? path : path.Split('/')[^1], ignoreCase: false));
}
