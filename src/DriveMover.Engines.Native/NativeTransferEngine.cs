using System.Diagnostics;
using System.Security.Cryptography;
using DriveMover.Application;
using DriveMover.Domain;
using static DriveMover.Engines.Native.NativePathSafety;

namespace DriveMover.Engines.Native;

public sealed class NativeTransferEngine : ITransferEngine
{
    private readonly NativeMigrationPlanner _planner = new();
    public EnginePreference Kind => EnginePreference.Native;
    public bool SupportsZeroLocalFileCopies => false;

    public Task<MigrationPlan> PlanAsync(MigrationRequest request, CancellationToken cancellationToken = default) =>
        Task.Run(() => _planner.CreateAsync(request, cancellationToken), cancellationToken);

    public async Task<MigrationResult> CopyAsync(MigrationRequest request,
        IProgress<MigrationProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        if (request.ConflictPolicy == ConflictPolicy.ReplaceApproved)
            throw new InvalidOperationException("Replacement requires an explicitly reviewed migration plan.");
        progress?.Report(new MigrationProgress(MigrationPhase.Scanning, 0, 0, 0, 0));
        var plan = await Task.Run(() => _planner.CreateAsync(request, cancellationToken,
            inspection => progress?.Report(new(MigrationPhase.Scanning, 0, 0, 0, 0, Inspection: inspection))), cancellationToken).ConfigureAwait(false);
        return await CopyValidatedPlanAsync(plan, progress, cancellationToken).ConfigureAwait(false);
    }

    public async Task<MigrationResult> ExecutePlanAsync(MigrationPlan plan, IProgress<MigrationProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(plan);
        RequireRunnable(plan);
        progress?.Report(new MigrationProgress(MigrationPhase.Scanning, 0, 0, 0, 0));
        var current = await Task.Run(() => _planner.CreateAsync(plan.Request, cancellationToken,
            inspection => progress?.Report(new(MigrationPhase.Scanning, plan.TotalBytes, 0, plan.Files.Count, 0,
                Inspection: inspection.Stage == MigrationInspectionStage.ListingSource
                    ? inspection with { EstimatedTotal = plan.ReviewedSourceEntries } : inspection))), cancellationToken).ConfigureAwait(false);
        RequireRunnable(current);
        ValidateReviewedPlan(plan, current);
        return await CopyValidatedPlanAsync(current, progress, cancellationToken).ConfigureAwait(false);
    }

    private static void RequireRunnable(MigrationPlan plan)
    {
        if (!plan.CanStart)
        {
            var details = plan.Issues.FirstOrDefault(issue => issue.IsBlocking);
            var conflict = plan.Files.FirstOrDefault(file => file.Disposition == FileDisposition.Conflict);
            throw new IOException(details is not null ? $"{details.Path}: {details.Message}"
                : $"Different destination entry already exists: {conflict?.RelativePath}");
        }
    }

    public async Task<MigrationResult> VerifyPlanAsync(MigrationPlan plan, IProgress<MigrationProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var source = Normalize(plan.Request.SourcePath);
        var destination = Normalize(plan.Request.DestinationPath);
        var receipts = new List<VerifiedFile>();
        var issues = new List<PlanIssue>();
        var total = plan.TotalBytes;
        var fileCount = plan.Files.Count;
        foreach (var root in new[] { (Path: destination, IsDestination: true), (Path: source, IsDestination: false) })
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                CheckAncestors(root.Path);
                var attributes = RequireSafeExisting(root.Path);
                if (root.IsDestination && !attributes.HasFlag(FileAttributes.Directory))
                    throw new IOException("The reviewed destination root is not a directory.");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
            { issues.Add(new(root.Path, ex.Message)); }
        }
        if (issues.Count > 0)
        {
            progress?.Report(new(MigrationPhase.Unverified, total, 0, fileCount, 0,
                ActualBytesCopied: 0, VerifiedBytes: 0, SentBytes: 0));
            return new(0, 0, plan.Request, receipts, 0, issues);
        }
        long bytes = 0;
        var checkedFiles = 0;
        progress?.Report(new(MigrationPhase.Verifying, total, 0, fileCount, 0,
            Inspection: new(MigrationInspectionStage.VerifyingFiles, 0, fileCount)));
        foreach (var file in plan.Files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var sourcePath = Normalize(file.SourcePath);
                var destinationPath = Normalize(file.DestinationPath);
                if ((!Equal(sourcePath, source) && !IsWithin(sourcePath, source)) ||
                    !IsWithin(destinationPath, destination) || Equal(sourcePath, destinationPath) ||
                    !Equal(file.SourcePath, sourcePath) || !Equal(file.DestinationPath, destinationPath))
                    throw new IOException("File is outside the reviewed scope.");
                CheckSource(file);
                CheckAncestors(file.DestinationPath);
                RequireSafeExisting(file.DestinationPath);
                var hash = await HashAsync(file.SourcePath, cancellationToken);
                if (hash != await HashAsync(file.DestinationPath, cancellationToken))
                    throw new IOException("Destination checksum differs.");
                CheckSource(file);
                receipts.Add(Receipt(file, hash));
                bytes += file.Length;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
            { issues.Add(new(file.RelativePath, ex.Message)); }
            progress?.Report(new(MigrationPhase.Verifying, total, bytes, fileCount,
                receipts.Count, file.RelativePath, 0, bytes, 0,
                Inspection: new(MigrationInspectionStage.VerifyingFiles, ++checkedFiles, fileCount)));
        }
        var checkedFolders = 0;
        if (plan.DestinationDirectories.Count > 0)
            progress?.Report(new(MigrationPhase.Verifying, total, bytes, fileCount, receipts.Count,
                ActualBytesCopied: 0, VerifiedBytes: bytes, SentBytes: 0,
                Inspection: new(MigrationInspectionStage.VerifyingFolders, 0, plan.DestinationDirectories.Count)));
        foreach (var directory in plan.DestinationDirectories)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                if (!Equal(directory, Normalize(directory)) || !Equal(directory, destination) && !IsWithin(directory, destination))
                    throw new IOException("Directory is outside the reviewed scope.");
                CheckAncestors(directory);
                if (!Directory.Exists(directory)) throw new IOException("Destination directory is missing.");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
            { issues.Add(new(directory, ex.Message)); }
            progress?.Report(new(MigrationPhase.Verifying, total, bytes, fileCount, receipts.Count,
                ActualBytesCopied: 0, VerifiedBytes: bytes, SentBytes: 0,
                Inspection: new(MigrationInspectionStage.VerifyingFolders, ++checkedFolders, plan.DestinationDirectories.Count)));
        }
        return new(receipts.Count, bytes, plan.Request, receipts, 0, issues);
    }

    private static void ValidateReviewedPlan(MigrationPlan approved, MigrationPlan current)
    {
        if (approved.Files.Count != current.Files.Count ||
            !new HashSet<string>(approved.DestinationDirectories, Comparer).SetEquals(current.DestinationDirectories))
            throw new IOException("The selection changed. Review a fresh migration plan before continuing.");
        var previous = approved.Files.ToDictionary(file => file.RelativePath, Comparer);
        foreach (var file in current.Files)
        {
            if (!previous.TryGetValue(file.RelativePath, out var original) ||
                !Equal(original.SourcePath, file.SourcePath) || !Equal(original.DestinationPath, file.DestinationPath) ||
                original.Length != file.Length || original.ModifiedUtc != file.ModifiedUtc ||
                (file.Disposition != FileDisposition.Identical &&
                 (file.Disposition != original.Disposition || file.DestinationHash != original.DestinationHash)))
                throw new IOException($"Migration plan changed for {file.RelativePath}. Review it again before copying.");
        }
    }

    private static async Task<MigrationResult> CopyValidatedPlanAsync(MigrationPlan plan,
        IProgress<MigrationProgress>? progress, CancellationToken token)
    {
        RequireRunnable(plan);
        using var limits = TransferLimits.Begin(plan.Request);
        token.ThrowIfCancellationRequested();
        CheckAncestors(plan.Request.DestinationPath);
        if (plan.Files.Any(file => file.Disposition != FileDisposition.Identical) ||
            plan.DestinationDirectories.Any(directory => !Directory.Exists(directory)))
            ProbeWritableDestination(plan.Request.DestinationPath);
        foreach (var directory in plan.DestinationDirectories)
        {
            token.ThrowIfCancellationRequested();
            CheckAncestors(directory);
            Directory.CreateDirectory(directory);
            CheckAncestors(directory);
        }

        var total = plan.TotalBytes;
        var receipts = new VerifiedFile[plan.Files.Count];
        var next = -1;
        var transferred = 0L;
        var actualCopied = 0L;
        var verifiedBytes = 0L;
        var verifiedFiles = 0;
        var progressLock = new object();
        var stopwatch = Stopwatch.StartNew();
        long lastReport = -100;
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
        var workerToken = cancellation.Token;
        using var staging = !string.IsNullOrWhiteSpace(plan.Request.StagingDirectory)
            ? DiskStagingWorkspace.Open(
                plan.Request.StagingDirectory,
                plan.Request.StagingBudgetMiB,
                CanonicalOverlapPath(Normalize(plan.Request.SourcePath)),
                CanonicalOverlapPath(Normalize(plan.Request.DestinationPath)),
                RequireSafeExisting(Normalize(plan.Request.SourcePath)).HasFlag(FileAttributes.Directory))
            : null;

        void Report(long bytes, bool copied, string file)
        {
            lock (progressLock)
            {
                transferred += bytes;
                if (copied) actualCopied += bytes;
                if (stopwatch.ElapsedMilliseconds - lastReport < 100) return;
                lastReport = stopwatch.ElapsedMilliseconds;
                progress?.Report(new MigrationProgress(MigrationPhase.Copying, total, transferred,
                    plan.Files.Count, verifiedFiles, file, actualCopied, verifiedBytes, actualCopied,
                    ThrottleWaits: TransferLimits.Waits));
            }
        }

        async Task WorkerAsync()
        {
            // The budget governs payload buffers. Protocol, metadata and hash buffers are separate.
            byte[]? buffer = null;
            try
            {
                while (true)
                {
                    workerToken.ThrowIfCancellationRequested();
                    var index = Interlocked.Increment(ref next);
                    if (index >= plan.Files.Count) return;
                    var file = plan.Files[index];
                    if (file.Disposition != FileDisposition.Identical)
                        buffer ??= GC.AllocateUninitializedArray<byte>(checked(plan.Request.BufferMiB * 1024 * 1024));
                    var receipt = await CopyFileAsync(file, buffer, staging, (bytes, copied) => Report(bytes, copied, file.RelativePath),
                        workerToken).ConfigureAwait(false);
                    receipts[index] = receipt;
                    lock (progressLock)
                    {
                        verifiedFiles++;
                        verifiedBytes += receipt.Length;
                        progress?.Report(new MigrationProgress(MigrationPhase.Verifying, total,
                            transferred, plan.Files.Count, verifiedFiles, file.RelativePath, actualCopied, verifiedBytes, actualCopied,
                            ThrottleWaits: TransferLimits.Waits));
                    }
                }
            }
            catch (OutOfMemoryException ex)
            {
                cancellation.Cancel();
                throw new IOException("Unable to allocate the configured transfer buffer. Review the memory budget.", ex);
            }
            catch
            {
                cancellation.Cancel();
                throw;
            }
            finally { if (buffer is not null) CryptographicOperations.ZeroMemory(buffer); }
        }

        progress?.Report(new MigrationProgress(MigrationPhase.Copying, total, 0, plan.Files.Count, 0));
        var workers = Enumerable.Range(0, Math.Min(plan.EffectiveParallelTransfers, plan.Files.Count))
            .Select(_ => Task.Run(WorkerAsync, CancellationToken.None)).ToArray();
        await Task.WhenAll(workers).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        progress?.Report(new MigrationProgress(MigrationPhase.Completed, total, verifiedBytes,
            plan.Files.Count, verifiedFiles, ActualBytesCopied: actualCopied, VerifiedBytes: verifiedBytes,
            SentBytes: actualCopied, ThrottleWaits: TransferLimits.Waits));
        return new MigrationResult(verifiedFiles, verifiedBytes, plan.Request, receipts, actualCopied);
    }

    private static void ProbeWritableDestination(string destination)
    {
        // A dry run creates nothing. Test write access immediately before a real transfer.
        var path = Path.Combine(destination, $".drivemover-{Guid.NewGuid():N}.probe");
        var created = false;
        try
        {
            using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                created = true;
        }
        finally
        {
            if (created) File.Delete(path);
        }
    }

    private static async Task<VerifiedFile> CopyFileAsync(PlannedFile file, byte[]? buffer,
        DiskStagingWorkspace? staging, Action<long, bool> report, CancellationToken token)
    {
        CheckSource(file);
        CheckAncestors(file.DestinationPath);
        var attributes = TryAttributes(file.DestinationPath);
        if (attributes.HasValue)
        {
            RequireSafeExisting(file.DestinationPath);
            if (attributes.Value.HasFlag(FileAttributes.Directory))
                throw new IOException($"A destination folder conflicts with {file.RelativePath}.");
            var sourceHash = await HashAsync(file.SourcePath, token).ConfigureAwait(false);
            var destinationHash = await HashAsync(file.DestinationPath, token).ConfigureAwait(false);
            CheckSource(file);
            if (sourceHash == destinationHash)
            {
                report(file.Length, false);
                return Receipt(file, sourceHash);
            }
            if (file.Disposition != FileDisposition.Replace || destinationHash != file.DestinationHash)
                throw new IOException($"Destination changed or conflicts: {file.RelativePath}");
        }
        else if (file.Disposition == FileDisposition.Replace || file.Disposition == FileDisposition.Identical)
        {
            throw new IOException($"The reviewed destination disappeared: {file.RelativePath}");
        }

        if (buffer is null) throw new IOException($"The verified destination changed: {file.RelativePath}");
        return await TransferAndPublishAsync(file, buffer, staging, bytes => report(bytes, true), token).ConfigureAwait(false);
    }

    private static async Task<VerifiedFile> TransferAndPublishAsync(PlannedFile file, byte[] buffer,
        DiskStagingWorkspace? staging, Action<long> report, CancellationToken token)
    {
        var directory = Path.GetDirectoryName(file.DestinationPath)!;
        var temporary = Path.Combine(directory, $".drivemover-{Guid.NewGuid():N}.partial");
        var backup = Path.Combine(directory, $".drivemover-{Guid.NewGuid():N}.backup");
        var created = false;
        var replaced = false;
        await using var stageLease = staging is not null ? await staging.LeaseAsync(file.Length, token).ConfigureAwait(false) : null;
        try
        {
            string expected;
            if (stageLease is not null)
            {
                using (var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
                {
                    await using var input = OpenRead(file.SourcePath);
                    await using var stagedOut = new FileStream(stageLease.StageFilePath, FileMode.CreateNew, FileAccess.Write,
                        FileShare.None, 1, FileOptions.Asynchronous | FileOptions.SequentialScan);
                    int count;
                    while ((count = await input.ReadAsync(buffer, token).ConfigureAwait(false)) != 0)
                    {
                        await TransferLimits.BandwidthAsync(count, token);
                        await stagedOut.WriteAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
                        hash.AppendData(buffer, 0, count);
                        report(count);
                    }
                    await stagedOut.FlushAsync(token).ConfigureAwait(false);
                    expected = Convert.ToHexString(hash.GetHashAndReset());
                }
                CheckSource(file);
                if (await HashAsync(stageLease.StageFilePath, token).ConfigureAwait(false) != expected)
                    throw new IOException($"Temporary staged checksum mismatch: {file.RelativePath}");

                await using (var stagedIn = OpenRead(stageLease.StageFilePath))
                await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write,
                    FileShare.None, 1, FileOptions.Asynchronous | FileOptions.SequentialScan))
                {
                    created = true;
                    int count;
                    while ((count = await stagedIn.ReadAsync(buffer, token).ConfigureAwait(false)) != 0)
                        await output.WriteAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
                    await output.FlushAsync(token).ConfigureAwait(false);
                }
            }
            else
            {
                using (var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
                {
                    await using var input = OpenRead(file.SourcePath);
                    await using var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write,
                        FileShare.None, 1, FileOptions.Asynchronous | FileOptions.SequentialScan);
                    created = true;
                    int count;
                    while ((count = await input.ReadAsync(buffer, token).ConfigureAwait(false)) != 0)
                    {
                        await TransferLimits.BandwidthAsync(count, token);
                        await output.WriteAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
                        hash.AppendData(buffer, 0, count);
                        report(count);
                    }
                    await output.FlushAsync(token).ConfigureAwait(false);
                    expected = Convert.ToHexString(hash.GetHashAndReset());
                }
                CheckSource(file);
            }
            if (await HashAsync(temporary, token).ConfigureAwait(false) != expected)
                throw new IOException($"Temporary destination checksum mismatch: {file.RelativePath}");
            File.SetLastWriteTimeUtc(temporary, file.ModifiedUtc);
            CheckAncestors(file.DestinationPath);
            token.ThrowIfCancellationRequested();
            if (file.Disposition == FileDisposition.Replace)
            {
                if (await HashAsync(file.DestinationPath, token).ConfigureAwait(false) != file.DestinationHash)
                    throw new IOException($"Destination changed after replacement approval: {file.RelativePath}");
                // Keep the replaced object until its approved identity and the new data are verified.
                File.Replace(temporary, file.DestinationPath, backup);
                replaced = true;
            }
            else File.Move(temporary, file.DestinationPath, overwrite: false);
            created = false;

            if (replaced && await HashAsync(backup, token).ConfigureAwait(false) != file.DestinationHash)
                throw new IOException($"A concurrent replacement changed the destination. Previous data was retained at {backup}.");
            if (await HashAsync(file.DestinationPath, token).ConfigureAwait(false) != expected)
                throw new IOException($"Final destination checksum mismatch: {file.RelativePath}");
            if (replaced) File.Delete(backup);
            return Receipt(file, expected);
        }
        catch (Exception ex) when ((replaced || File.Exists(backup)) &&
            ex is IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            // On an interrupted replacement the backup is intentionally retained for recovery.
            throw new IOException($"{ex.Message} Previous destination recovery file: {backup}", ex);
        }
        finally
        {
            if (created && File.Exists(temporary)) File.Delete(temporary);
        }
    }

    private static VerifiedFile Receipt(PlannedFile file, string sha256) =>
        new(file.SourcePath, file.DestinationPath, file.Length, file.ModifiedUtc, sha256);

    public async Task<CleanupResult> CleanupAsync(MigrationResult result, string confirmation,
        bool destinationAvailabilityConfirmed, CancellationToken cancellationToken = default)
    {
        if (result.Request is not { Action: MigrationAction.MoveAfterVerification } request || result.VerifiedItems is null)
            throw new InvalidOperationException("A completed, verified move-intent migration is required for cleanup.");
        if (confirmation != "DELETE" || !destinationAvailabilityConfirmed)
            throw new InvalidOperationException("Confirm destination availability, including cloud upload where applicable, and type DELETE.");

        var source = Normalize(request.SourcePath);
        var destination = Normalize(request.DestinationPath);
        var deleted = 0;
        var absent = 0;
        var issues = new List<PlanIssue>();
        foreach (var item in result.VerifiedItems)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var sourcePath = Normalize(item.SourcePath);
                var destinationPath = Normalize(item.DestinationPath);
                if ((!Equal(sourcePath, source) && !IsWithin(sourcePath, source)) ||
                    !IsWithin(destinationPath, destination) || Equal(sourcePath, destinationPath))
                    throw new IOException("Receipt is outside the confirmed migration scope.");
                CheckAncestors(sourcePath);
                CheckAncestors(destinationPath);
                if (!TryAttributes(sourcePath).HasValue) { absent++; continue; }
                var file = new PlannedFile(Path.GetFileName(sourcePath), sourcePath, destinationPath,
                    item.Length, item.SourceModifiedUtc, FileDisposition.Identical);
                CheckSource(file);
                if (await HashAsync(sourcePath, cancellationToken).ConfigureAwait(false) != item.Sha256 ||
                    await HashAsync(destinationPath, cancellationToken).ConfigureAwait(false) != item.Sha256)
                    throw new IOException("Source or destination no longer matches the verified receipt.");
                await RemoveVerifiedSourceAsync(item, cancellationToken).ConfigureAwait(false);
                deleted++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
            {
                issues.Add(new PlanIssue(item.SourcePath, ex.Message));
            }
        }
        return new CleanupResult(deleted, absent, issues);
    }

    private static async Task RemoveVerifiedSourceAsync(VerifiedFile item, CancellationToken token)
    {
        var source = item.SourcePath;
        var quarantine = Path.Combine(Path.GetDirectoryName(source)!, $".drivemover-{Guid.NewGuid():N}.cleanup");
        token.ThrowIfCancellationRequested();
        CheckAncestors(source);
        File.Move(source, quarantine, overwrite: false);
        try
        {
            // The rename is same-directory and recoverable. Recheck the actual moved file before deletion.
            if (await HashAsync(quarantine, token).ConfigureAwait(false) != item.Sha256 ||
                await HashAsync(item.DestinationPath, token).ConfigureAwait(false) != item.Sha256)
                throw new IOException("The source or destination changed during cleanup.");
            token.ThrowIfCancellationRequested();
            File.Delete(quarantine);
        }
        catch
        {
            if (File.Exists(quarantine))
            {
                if (TryAttributes(source).HasValue)
                    throw new IOException($"Original data was retained at {quarantine}; the source name is now occupied.");
                File.Move(quarantine, source, overwrite: false);
            }
            throw;
        }
    }
}
