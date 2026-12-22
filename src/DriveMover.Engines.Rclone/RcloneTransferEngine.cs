using System.IO.Enumeration;
using System.Text.Json;
using DriveMover.Application;
using DriveMover.Domain;

namespace DriveMover.Engines.Rclone;

public sealed class RcloneTransferEngine(IRcloneRunner runner, CloudConnections connections, ICloudPublisher publisher) : ITransferEngine
{
    public EnginePreference Kind => EnginePreference.Rclone;
    public bool SupportsZeroLocalFileCopies => true;

    private sealed record Entry(string Path, long Size, DateTime ModTime, bool IsDir,
        Dictionary<string, string>? Hashes, string? MimeType, string? ID = null);
    private sealed class DuplicateRemotePathException(string path) : IOException("Remote contains duplicate paths. Resolve duplicate names before migration.")
    {
        public string RemotePath { get; } = path;
    }

    private static bool Under(string path, string root) => path == root || path.StartsWith(root + "/", StringComparison.Ordinal);

    private static string? CommonHash(IReadOnlyDictionary<string, string>? first, IReadOnlyDictionary<string, string>? second)
    {
        if (first is null || second is null) return null;
        foreach (var algorithm in new[] { "sha256", "sha1", "md5" })
        {
            if (!first.TryGetValue(algorithm, out var a) || !second.TryGetValue(algorithm, out var b) ||
                string.IsNullOrWhiteSpace(a) || string.IsNullOrWhiteSpace(b)) continue;
            return a.Equals(b, StringComparison.OrdinalIgnoreCase) ? $"{algorithm}:{a}" : "";
        }
        return null;
    }

    private static async Task<Dictionary<string, Entry>> ListAsync(IRcloneRunner reader, RemoteLocation root, bool allowMissing,
        CancellationToken token, Action<int>? discovered = null)
    {
        RcloneListingResponse<Entry> listing;
        for (var attempt = 0; ; attempt++)
        {
            discovered?.Invoke(0);
            listing = await reader.ListAsync<Entry>(["lsjson", root.Argument, "--recursive", "--hash"], token, discovered);
            if (attempt == 3 || listing.Response.Failure is not (RcloneFailure.Transient or RcloneFailure.RateLimited)) break;
            await Task.Delay(listing.Response.RetryAfter ?? TimeSpan.FromSeconds(Math.Pow(2, attempt + 1)), token);
        }
        if (allowMissing && listing.Response.Failure == RcloneFailure.Missing) return new(StringComparer.Ordinal);
        listing.Response.RequireSuccess();
        var result = new Dictionary<string, Entry>(StringComparer.Ordinal);
        foreach (var entry in listing.Entries)
        {
            if (!RemoteLocation.ValidRelative(entry.Path)) throw new IOException("Remote contains a path that cannot be safely transferred.");
            if (!result.TryAdd(entry.Path, entry)) throw new DuplicateRemotePathException(entry.Path);
        }
        return result;
    }

    public async Task<MigrationPlan> PlanAsync(MigrationRequest request, CancellationToken cancellationToken = default)
    {
        using var lease = connections.AcquireLease();
        using var limits = TransferLimits.Begin(request);
        return await CreatePlanAsync(request, cancellationToken);
    }

    public async Task<MigrationPlan> PlanBoundAsync(MigrationRequest request, string sourceBinding, string destinationBinding,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceBinding);
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationBinding);
        using var lease = connections.AcquireLease();
        using var limits = TransferLimits.Begin(request);
        return await CreatePlanAsync(request, cancellationToken, sourceBinding, destinationBinding);
    }

    private async Task<MigrationPlan> CreatePlanAsync(MigrationRequest request, CancellationToken cancellationToken,
        string? expectedSourceBinding = null, string? expectedDestinationBinding = null,
        Action<MigrationInspectionProgress>? inspection = null)
    {
        var parallel = MigrationRouter.ValidateResources(request);
        var source = RemoteLocation.Parse(request.SourcePath);
        var destination = RemoteLocation.Parse(request.DestinationPath);
        if (request.Action != MigrationAction.Copy || request.ConflictPolicy != ConflictPolicy.VerifyOrFail)
            throw new NotSupportedException("Direct cloud migration supports copy with VerifyOrFail conflict protection.");
        var from = await connections.RequireAsync(source.Name, cancellationToken);
        var to = await connections.RequireAsync(destination.Name, cancellationToken);
        if (from.Provider == to.Provider)
            throw new NotSupportedException("Choose different cloud providers for this direct migration.");
        if (to.Provider == "drive" && to.Scope == "drive.readonly")
            throw new IOException("Google Drive destination requires write authorization.");
        var sourceRead = await publisher.BindReadAsync(from, expectedSourceBinding, cancellationToken);
        var destinationRead = await publisher.BindReadAsync(to, expectedDestinationBinding, cancellationToken);
        var listingStart = System.Diagnostics.Stopwatch.GetTimestamp();
        var sourceReader = runner.WithSnapshot(sourceRead.Snapshot);
        var sourceEntries = await ListAsync(sourceReader, source, false, cancellationToken,
            count => inspection?.Invoke(new(MigrationInspectionStage.ListingSource, count)));
        if (System.Diagnostics.Stopwatch.GetElapsedTime(listingStart) >= TimeSpan.FromMinutes(1))
            destinationRead = await publisher.BindReadAsync(to, destinationRead.AccountBinding, cancellationToken);
        var destinationReader = runner.WithSnapshot(destinationRead.Snapshot);
        var destinationEntries = await ListAsync(destinationReader, destination, true, cancellationToken,
            count => inspection?.Invoke(new(MigrationInspectionStage.ListingDestination, count)));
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
        if (!CloudPublisher.CanPublishPath(destination.Folder))
            issues.Add(new(destination.ToString(), "Destination path uses provider-specific filename encoding that cannot be published safely."));
        var compared = 0;
        foreach (var entry in sourceEntries.Values.OrderBy(entry => entry.Path, StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            inspection?.Invoke(new(MigrationInspectionStage.CheckingEntries, compared++, sourceEntries.Count));
            var selected = selection.Count == 0 || selection.Any(value => Under(entry.Path, value) || entry.IsDir && Under(value, entry.Path));
            var excluded = entry.Path.Split('/').Select((_, index) => string.Join('/', entry.Path.Split('/').Take(index + 1)))
                .Any(path => Matches(filter.Exclude, path));
            if (!selected || excluded) { skipped++; continue; }
            destinationEntries.TryGetValue(entry.Path, out var existing);
            if (entry.IsDir)
            {
                if (!CloudPublisher.CanPublishPath(entry.Path))
                    issues.Add(new(entry.Path, "Provider-specific folder name encoding requires a separate migration."));
                if (existing is { IsDir: false }) issues.Add(new(entry.Path, "A destination file conflicts with a source folder."));
                if (existing is null) missingDirectories++;
                directories.Add(destination.Child(entry.Path).ToString());
                continue;
            }
            if ((!string.IsNullOrWhiteSpace(filter.Include) && !Matches(filter.Include, entry.Path)) ||
                (!string.IsNullOrWhiteSpace(filter.Extensions) && !Split(filter.Extensions).Any(ext =>
                    ext.TrimStart('.').Equals(Path.GetExtension(entry.Path).TrimStart('.'), StringComparison.OrdinalIgnoreCase))))
            { skipped++; continue; }
            if (entry.Size < 0 || (entry.MimeType?.StartsWith("application/vnd.google-apps.", StringComparison.Ordinal) ?? false))
            {
                issues.Add(new(entry.Path, "Provider-native document or unknown size requires a separate export strategy."));
                continue;
            }
            if (entry.Size < filter.MinimumBytes || entry.Size > filter.MaximumBytes)
            { skipped++; continue; }
            if (!CloudPublisher.CanPublishPath(entry.Path))
            {
                issues.Add(new(entry.Path, "Provider-specific filename encoding requires a separate migration."));
                continue;
            }
            var common = CommonHash(entry.Hashes, existing?.Hashes);
            var disposition = existing is null ? FileDisposition.Copy :
                !existing.IsDir && existing.Size == entry.Size && !string.IsNullOrEmpty(common) ? FileDisposition.Identical : FileDisposition.Conflict;
            if (disposition == FileDisposition.Conflict)
                issues.Add(new(entry.Path, "Destination exists and could not be established as identical."));
            files.Add(new(entry.Path, source.Child(entry.Path).ToString(), destination.Child(entry.Path).ToString(),
                entry.Size, entry.ModTime.ToUniversalTime(), disposition, common, entry.Hashes) { SourceObjectId = from.Provider == "drive" ? entry.ID : null });
        }
        inspection?.Invoke(new(MigrationInspectionStage.CheckingEntries, compared, sourceEntries.Count));

        long? capacity = null;
        var quota = await destinationReader.RunAsync(["about", destination.Argument, "--json"], cancellationToken);
        if (quota.ExitCode == 0)
        {
            using var json = JsonDocument.Parse(quota.Output);
            if (json.RootElement.TryGetProperty("free", out var free) && free.TryGetInt64(out var bytes)) capacity = bytes;
        }
        if (capacity < files.Where(file => file.Disposition == FileDisposition.Copy).Sum(file => file.Length))
            issues.Add(new(destination.ToString(), "Insufficient reported destination cloud capacity."));
        if (capacity is null) issues.Add(new(destination.ToString(), "Provider capacity is unknown.", false));
        issues.Add(new(destination.ToString(), "Direct cloud route uses memory buffers. OS paging and provider-side processing are outside DriveMover's control.", false));
        await RequireAccountBindingAsync(from, sourceRead.AccountBinding, cancellationToken);
        await RequireAccountBindingAsync(to, destinationRead.AccountBinding, cancellationToken);
        return new(request with { SourcePath = source.ToString(), DestinationPath = destination.ToString(), Engine = Kind },
            files, directories, issues, skipped, capacity, parallel, connections.Revision(), destinationRead.AccountBinding, sourceRead.AccountBinding,
            sourceEntries.Count, destinationEntries.Count, destinationEntries.Count + missingDirectories + files.Count(file => file.Disposition == FileDisposition.Copy));
    }

    public async Task<MigrationResult> CopyAsync(MigrationRequest request, IProgress<MigrationProgress>? progress = null,
        CancellationToken cancellationToken = default) =>
        await ExecutePlanAsync(await PlanAsync(request, cancellationToken), progress, cancellationToken);

    public async Task<MigrationResult> ExecutePlanAsync(MigrationPlan plan, IProgress<MigrationProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        using var limits = TransferLimits.Begin(plan.Request);
        var total = plan.TotalBytes;
        progress?.Report(new(MigrationPhase.Scanning, total, 0, plan.Files.Count, 0));
        using var lease = connections.AcquireLease();
        if (!plan.CanStart) throw new IOException("Resolve migration plan conflicts before starting.");
        if (string.IsNullOrWhiteSpace(plan.SourceAccountBinding) || string.IsNullOrWhiteSpace(plan.DestinationAccountBinding))
            throw new IOException("The reviewed plan must bind both cloud accounts. Review a new migration plan.");
        if (plan.ConnectionRevision != connections.Revision()) throw new IOException("Cloud connections changed since review. Review a new migration plan.");
        var fresh = await CreatePlanAsync(plan.Request, cancellationToken, plan.SourceAccountBinding, plan.DestinationAccountBinding,
            inspection => progress?.Report(new(MigrationPhase.Scanning, total, 0, plan.Files.Count, 0, Inspection: inspection with
            {
                EstimatedTotal = inspection.Stage switch
                {
                    MigrationInspectionStage.ListingSource => plan.ReviewedSourceEntries,
                    MigrationInspectionStage.ListingDestination => plan.DestinationListingEntries,
                    _ => null
                }
            })));
        if (fresh.SourceAccountBinding != plan.SourceAccountBinding || fresh.DestinationAccountBinding != plan.DestinationAccountBinding)
            throw new IOException("Source or destination account or root changed since review. Review a new migration plan.");
        if (!fresh.CanStart || !fresh.DestinationDirectories.SequenceEqual(plan.DestinationDirectories) ||
            fresh.Files.Count != plan.Files.Count ||
            fresh.Files.Zip(plan.Files).Any(pair => !SameSnapshot(pair.First, pair.Second) ||
                pair.Second.Disposition == FileDisposition.Identical && pair.First.Disposition != FileDisposition.Identical))
            throw new IOException("Remote selection or destination changed since review. Review a new migration plan.");
        var source = RemoteLocation.Parse(fresh.Request.SourcePath);
        var destination = RemoteLocation.Parse(fresh.Request.DestinationPath);
        var sourceConnection = await connections.RequireAsync(source.Name, cancellationToken);
        var targetConnection = await connections.RequireAsync(destination.Name, cancellationToken);
        var pending = fresh.Files.Where(file => file.Disposition == FileDisposition.Copy).ToArray();
        var alreadyVerified = fresh.Files.Where(file => file.Disposition == FileDisposition.Identical).Sum(file => file.Length);
        var identicalFiles = fresh.IdenticalFiles;
        long copied = 0;
        var published = 0;
        var retries = 0;
        DateTimeOffset? retryAt = null;
        void Report(MigrationPhase phase, long bytes, int verified = 0, MigrationInspectionProgress? inspection = null) =>
            progress?.Report(new(phase, total, bytes, plan.Files.Count, verified, ActualBytesCopied: copied,
                VerifiedBytes: alreadyVerified, SentBytes: TransferLimits.Sent, RetryAt: retryAt, RetryCount: retries,
                ThrottleWaits: TransferLimits.Waits, Inspection: inspection,
                PublishedFiles: published, SourceStorageRestricted: TransferLimits.SourceStorageRestricted, ApiWaitSeconds: TransferLimits.ApiWaitSeconds));
        // Directories are created without replacing objects, before provider-native create-only publication.
        var foldersPrepared = 0;
        var folderTotal = fresh.DestinationDirectories.Count + 1;
        var folderProgressLock = new object();
        void ReportFolders() => Report(MigrationPhase.Scanning, alreadyVerified, identicalFiles,
            new(MigrationInspectionStage.PreparingFolders, foldersPrepared, folderTotal));
        ReportFolders();
        var directories = new[] { destination }.Concat(fresh.DestinationDirectories.OrderBy(path => path.Length).Select(RemoteLocation.Parse)).ToArray();
        var copy = publisher.ForCopy(sourceConnection);
        await copy.PrepareDirectoriesAsync(targetConnection, directories, plan.DestinationAccountBinding, fresh.EffectiveParallelTransfers,
            () => { lock (folderProgressLock) { foldersPrepared++; ReportFolders(); } }, cancellationToken);
        Report(MigrationPhase.Copying, alreadyVerified, identicalFiles);

        // CreatePlanAsync validates the requested buffer and limits the effective
        // parallel count by the payload memory budget. Integer MiB also satisfies
        // Google Drive's resumable-upload chunk alignment.
        var chunk = fresh.Request.BufferMiB;
        var doubleBuffered = MigrationRouter.UsesDoubleBuffering(fresh.Request);
        var progressLock = new object();
        try
        {
            var tuning = TransferTuning.Current ?? new TransferTuning(fresh.Request);
            using var tuningScope = tuning.Attach();
            var cloud = copy as CloudPublisher;
            await SmallFilePipeline.RunAsync(pending, chunk, tuning,
                cloud is null ? null : (file, ct) => cloud.PrefetchAsync(file, plan.SourceAccountBinding!, ct),
                Publish, cancellationToken);

            async Task Publish(PlannedFile file, byte[]? data, CancellationToken token)
            {
                long fileBytes = 0;
                void OnProgress(long bytes)
                {
                    lock (progressLock)
                    {
                        var latest = Math.Clamp(bytes, fileBytes, file.Length);
                        copied += latest - fileBytes;
                        fileBytes = latest;
                        retryAt = null;
                        Report(MigrationPhase.Copying, Math.Min(total, alreadyVerified + copied), identicalFiles);
                    }
                }
                void Retrying()
                {
                    lock (progressLock)
                    {
                        retries++;
                        retryAt = TransferLimits.RetryAt;
                        Report(MigrationPhase.Retrying, alreadyVerified + copied, identicalFiles);
                    }
                }
                if (data is not null && cloud is not null)
                    await cloud.PublishPreparedAsync(targetConnection, file, chunk, OnProgress, Retrying, token,
                        plan.DestinationAccountBinding, plan.SourceAccountBinding, doubleBuffered, data);
                else
                    await copy.PublishAsync(targetConnection, file, chunk, OnProgress, Retrying, token,
                        plan.DestinationAccountBinding, plan.SourceAccountBinding, doubleBuffered);
                lock (progressLock)
                {
                    published++;
                    OnProgress(file.Length);
                }
            }
        }
        catch (Exception ex) when (cancellationToken.IsCancellationRequested)
        {
            var stages = TransferLimits.PossibleRecoveryObjects;
            var message = stages.Length == 0 ? "Cloud upload interrupted. Confirm the destination on retry."
                : "Cloud staging objects may remain: " + string.Join(", ", stages);
            throw new OperationCanceledException(message, ex, cancellationToken);
        }

        return await VerifyRemoteAsync(fresh, progress, copied, cancellationToken, TransferLimits.Sent, retries);
    }

    public async Task<MigrationResult> VerifyPlanAsync(MigrationPlan plan, IProgress<MigrationProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        using var lease = connections.AcquireLease();
        using var limits = TransferLimits.Begin(plan.Request);
        if (string.IsNullOrWhiteSpace(plan.SourceAccountBinding) || string.IsNullOrWhiteSpace(plan.DestinationAccountBinding) ||
            plan.ConnectionRevision != connections.Revision())
            throw new IOException("Cloud connections changed since review. Review a new migration plan.");
        return await VerifyRemoteAsync(plan, progress, 0, cancellationToken);
    }

    private async Task<MigrationResult> VerifyRemoteAsync(MigrationPlan plan, IProgress<MigrationProgress>? progress,
        long copied, CancellationToken cancellationToken, long sent = 0, int retries = 0)
    {
        var total = plan.TotalBytes;
        var source = RemoteLocation.Parse(plan.Request.SourcePath);
        var destination = RemoteLocation.Parse(plan.Request.DestinationPath);
        var sourceConnection = await connections.RequireAsync(source.Name, cancellationToken);
        var targetConnection = await connections.RequireAsync(destination.Name, cancellationToken);
        void Report(MigrationPhase phase, long bytes, int verified = 0, MigrationInspectionProgress? inspection = null) =>
            progress?.Report(new(phase, total, bytes, plan.Files.Count, verified, ActualBytesCopied: copied,
                VerifiedBytes: bytes, SentBytes: sent, RetryCount: retries, ThrottleWaits: TransferLimits.Waits, Inspection: inspection,
                ApiWaitSeconds: TransferLimits.ApiWaitSeconds));
        Report(MigrationPhase.Verifying, 0);
        Dictionary<string, Entry> afterSource, afterDestination;
        try
        {
            var verifiedSource = await publisher.BindReadAsync(sourceConnection, plan.SourceAccountBinding!, cancellationToken);
            var verifiedDestination = await publisher.BindReadAsync(targetConnection, plan.DestinationAccountBinding!, cancellationToken);
            var listingStart = System.Diagnostics.Stopwatch.GetTimestamp();
            afterSource = await ListAsync(runner.WithSnapshot(verifiedSource.Snapshot), source, false, cancellationToken,
                count => Report(MigrationPhase.Verifying, 0, inspection: new(MigrationInspectionStage.ListingSource, count, EstimatedTotal: plan.ReviewedSourceEntries)));
            if (System.Diagnostics.Stopwatch.GetElapsedTime(listingStart) >= TimeSpan.FromMinutes(1))
                verifiedDestination = await publisher.BindReadAsync(targetConnection, verifiedDestination.AccountBinding, cancellationToken);
            try
            {
                afterDestination = await ListAsync(runner.WithSnapshot(verifiedDestination.Snapshot), destination, false, cancellationToken,
                    count => Report(MigrationPhase.Verifying, 0, inspection: new(MigrationInspectionStage.ListingDestination, count,
                        EstimatedTotal: plan.ProjectedDestinationListingEntries)));
            }
            catch (RcloneException ex) when (ex.Failure == RcloneFailure.Missing)
            {
                Report(MigrationPhase.Unverified, 0);
                return new(0, 0, plan.Request, BytesCopied: copied, VerificationIssues:
                    [new(destination.ToString(), "The reviewed destination root is missing.")], ProviderVerified: true);
            }
            await RequireAccountBindingAsync(sourceConnection, plan.SourceAccountBinding!, cancellationToken);
            await RequireAccountBindingAsync(targetConnection, plan.DestinationAccountBinding!, cancellationToken);
        }
        catch (DuplicateRemotePathException ex)
        {
            Report(MigrationPhase.Unverified, 0);
            return new(0, 0, plan.Request, BytesCopied: copied, VerificationIssues:
                [new(ex.RemotePath, "Duplicate provider paths prevent verification. Both objects were preserved.")], ProviderVerified: true);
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
            if (original is null || original.IsDir || original.Size != file.Length || original.ModTime.ToUniversalTime() != file.ModifiedUtc ||
                (file.SourceHashes is { Count: > 0 } && string.IsNullOrEmpty(CommonHash(file.SourceHashes, original.Hashes))) ||
                target is null || target.IsDir || target.Size != file.Length)
                issues.Add(new(file.RelativePath, "Source changed or destination size could not be verified."));
            else if (string.IsNullOrEmpty(CommonHash(file.SourceHashes, target.Hashes)))
                issues.Add(new(file.RelativePath, "No matching common provider hash. File is unverified."));
            else { verified++; verifiedBytes += file.Length; }
        }
        Report(MigrationPhase.Verifying, verifiedBytes, verified, new(MigrationInspectionStage.VerifyingFiles, checkedFiles, plan.Files.Count));
        var checkedFolders = 0;
        foreach (var folder in plan.DestinationDirectories)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Report(MigrationPhase.Verifying, verifiedBytes, verified, new(MigrationInspectionStage.VerifyingFolders, checkedFolders++, plan.DestinationDirectories.Count));
            var parsed = RemoteLocation.Parse(folder);
            if (parsed.Name != destination.Name || (destination.Folder.Length > 0 && !parsed.Folder.StartsWith(destination.Folder + "/", StringComparison.Ordinal)))
            {
                issues.Add(new(folder, "Destination folder is outside the reviewed scope."));
                continue;
            }
            var relative = RemoteLocation.Parse(folder).Folder[(destination.Folder.Length == 0 ? 0 : destination.Folder.Length + 1)..];
            if (!afterDestination.TryGetValue(relative, out var target) || !target.IsDir)
                issues.Add(new(relative, "Destination folder was not verified."));
        }
        if (plan.DestinationDirectories.Count > 0)
            Report(MigrationPhase.Verifying, verifiedBytes, verified, new(MigrationInspectionStage.VerifyingFolders, checkedFolders, plan.DestinationDirectories.Count));
        Report(issues.Count == 0 ? MigrationPhase.Completed : MigrationPhase.Unverified, verifiedBytes, verified);
        return new(verified, verifiedBytes, plan.Request, BytesCopied: copied, VerificationIssues: issues, ProviderVerified: true);
    }

    private async Task RequireAccountBindingAsync(CloudConnection destination, string expectedBinding, CancellationToken token)
    {
        if (await publisher.GetAccountBindingAsync(destination, token) != expectedBinding)
            throw new IOException($"Connection '{destination.Name}' account or root changed since review. Review a new migration plan.");
    }

    private static bool SameSnapshot(PlannedFile a, PlannedFile b) =>
        a.RelativePath == b.RelativePath && a.SourcePath == b.SourcePath && a.DestinationPath == b.DestinationPath &&
        a.Length == b.Length && a.ModifiedUtc == b.ModifiedUtc && CommonHash(a.SourceHashes, b.SourceHashes) != "";


    private static string[] Split(string text) => text.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
    private static bool Matches(string patterns, string path) => Split(patterns).Any(pattern =>
        FileSystemName.MatchesSimpleExpression(pattern, pattern.Contains('/') ? path : path.Split('/')[^1], false));
}
