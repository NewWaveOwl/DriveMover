using System.IO.Enumeration;
using System.Text.Json;
using DriveMover.Application;
using DriveMover.Domain;

namespace DriveMover.Engines.Rclone;

public sealed class RcloneTransferEngine(IRcloneRunner runner, CloudConnections connections) : ITransferEngine
{
    public EnginePreference Kind => EnginePreference.Rclone;
    public bool SupportsZeroLocalFileCopies => true;

    private sealed record Entry(string Path, long Size, DateTime ModTime, bool IsDir,
        Dictionary<string, string>? Hashes, string? MimeType);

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

    private async Task<Dictionary<string, Entry>> ListAsync(RemoteLocation root, bool allowMissing, CancellationToken token)
    {
        var response = await RetryAsync(["lsjson", root.Argument, "--recursive", "--hash"], token);
        if (allowMissing && response.Failure == RcloneFailure.Missing) return new(StringComparer.Ordinal);
        response.RequireSuccess();
        var entries = JsonSerializer.Deserialize<Entry[]>(response.Output) ?? throw new IOException("Invalid remote listing.");
        var result = new Dictionary<string, Entry>(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            if (!RemoteLocation.ValidRelative(entry.Path)) throw new IOException("Remote contains a path that cannot be safely transferred.");
            if (!result.TryAdd(entry.Path, entry)) throw new IOException("Remote contains duplicate paths. Resolve duplicate names before migration.");
        }
        return result;
    }

    public async Task<MigrationPlan> PlanAsync(MigrationRequest request, CancellationToken cancellationToken = default)
    {
        using var lease = connections.AcquireLease();
        return await CreatePlanAsync(request, cancellationToken);
    }

    private async Task<MigrationPlan> CreatePlanAsync(MigrationRequest request, CancellationToken cancellationToken)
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
        var sourceEntries = await ListAsync(source, false, cancellationToken);
        var destinationEntries = await ListAsync(destination, true, cancellationToken);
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
        foreach (var entry in sourceEntries.Values.OrderBy(entry => entry.Path, StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var selected = selection.Count == 0 || selection.Any(value => Under(entry.Path, value) || entry.IsDir && Under(value, entry.Path));
            var excluded = entry.Path.Split('/').Select((_, index) => string.Join('/', entry.Path.Split('/').Take(index + 1)))
                .Any(path => Matches(filter.Exclude, path));
            if (!selected || excluded) { skipped++; continue; }
            destinationEntries.TryGetValue(entry.Path, out var existing);
            if (entry.IsDir)
            {
                if (existing is { IsDir: false }) issues.Add(new(entry.Path, "A destination file conflicts with a source folder."));
                directories.Add(destination.Child(entry.Path).ToString());
                continue;
            }
            if ((!string.IsNullOrWhiteSpace(filter.Include) && !Matches(filter.Include, entry.Path)) ||
                (!string.IsNullOrWhiteSpace(filter.Extensions) && !Split(filter.Extensions).Any(ext =>
                    ext.TrimStart('.').Equals(Path.GetExtension(entry.Path).TrimStart('.'), StringComparison.OrdinalIgnoreCase))) ||
                entry.Size < filter.MinimumBytes || entry.Size > filter.MaximumBytes)
            { skipped++; continue; }
            if (entry.Size < 0 || (entry.MimeType?.StartsWith("application/vnd.google-apps.", StringComparison.Ordinal) ?? false))
            {
                issues.Add(new(entry.Path, "Provider-native document or unknown size requires a separate export strategy."));
                continue;
            }
            var common = CommonHash(entry.Hashes, existing?.Hashes);
            var disposition = existing is null ? FileDisposition.Copy :
                !existing.IsDir && existing.Size == entry.Size && !string.IsNullOrEmpty(common) ? FileDisposition.Identical : FileDisposition.Conflict;
            if (disposition == FileDisposition.Conflict)
                issues.Add(new(entry.Path, "Destination exists and could not be established as identical."));
            files.Add(new(entry.Path, source.Child(entry.Path).ToString(), destination.Child(entry.Path).ToString(),
                entry.Size, entry.ModTime.ToUniversalTime(), disposition, common, entry.Hashes));
        }

        long? capacity = null;
        var quota = await runner.RunAsync(["about", destination.Argument, "--json"], cancellationToken);
        if (quota.ExitCode == 0)
        {
            using var json = JsonDocument.Parse(quota.Output);
            if (json.RootElement.TryGetProperty("free", out var free) && free.TryGetInt64(out var bytes)) capacity = bytes;
        }
        if (capacity < files.Where(file => file.Disposition == FileDisposition.Copy).Sum(file => file.Length))
            issues.Add(new(destination.ToString(), "Insufficient reported destination cloud capacity."));
        if (capacity is null) issues.Add(new(destination.ToString(), "Provider capacity is unknown.", false));
        issues.Add(new(destination.ToString(), "Direct cloud route uses memory buffers. OS paging and provider-side processing are outside DriveMover's control.", false));
        return new(request with { SourcePath = source.ToString(), DestinationPath = destination.ToString(), Engine = Kind },
            files, directories, issues, skipped, capacity, parallel, connections.Revision());
    }

    public async Task<MigrationResult> CopyAsync(MigrationRequest request, IProgress<MigrationProgress>? progress = null,
        CancellationToken cancellationToken = default) =>
        await ExecutePlanAsync(await PlanAsync(request, cancellationToken), progress, cancellationToken);

    public async Task<MigrationResult> ExecutePlanAsync(MigrationPlan plan, IProgress<MigrationProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        using var lease = connections.AcquireLease();
        if (!plan.CanStart) throw new IOException("Resolve migration plan conflicts before starting.");
        if (plan.ConnectionRevision != connections.Revision()) throw new IOException("Cloud connections changed since review. Review a new migration plan.");
        var fresh = await CreatePlanAsync(plan.Request, cancellationToken);
        if (!fresh.CanStart || !fresh.DestinationDirectories.SequenceEqual(plan.DestinationDirectories) ||
            fresh.Files.Count != plan.Files.Count ||
            fresh.Files.Zip(plan.Files).Any(pair => !SameSnapshot(pair.First, pair.Second) ||
                pair.Second.Disposition == FileDisposition.Identical && pair.First.Disposition != FileDisposition.Identical))
            throw new IOException("Remote selection or destination changed since review. Review a new migration plan.");
        var source = RemoteLocation.Parse(fresh.Request.SourcePath);
        var destination = RemoteLocation.Parse(fresh.Request.DestinationPath);
        var pending = fresh.Files.Where(file => file.Disposition == FileDisposition.Copy).ToArray();
        var alreadyVerified = fresh.Files.Where(file => file.Disposition == FileDisposition.Identical).Sum(file => file.Length);
        long copied = 0;
        void Report(MigrationPhase phase, long bytes, int verified = 0) =>
            progress?.Report(new(phase, plan.TotalBytes, bytes, plan.Files.Count, verified, ActualBytesCopied: copied));
        Report(MigrationPhase.Copying, alreadyVerified, fresh.IdenticalFiles);
        // Only reviewed paths are passed to Rclone. No filesystem cache, local target, or manifest file.
        if (pending.Length > 0)
        {
            var chunk = fresh.Request.BufferMiB >= 8 ? 8 : fresh.Request.BufferMiB >= 4 ? 4 : fresh.Request.BufferMiB >= 2 ? 2 : 1;
            var args = new[] { "copy", source.Argument, destination.Argument, "--files-from-raw", "-",
                "--ignore-existing", "--immutable", "--checksum", "--no-update-modtime",
                "--buffer-size", "0", "--drive-chunk-size", $"{chunk}M", "--max-buffer-memory", $"{fresh.Request.MemoryBudgetMiB}M",
                "--transfers", fresh.EffectiveParallelTransfers.ToString(), "--checkers", fresh.EffectiveParallelTransfers.ToString(),
                "--multi-thread-streams", "0", "--retries", "1", "--low-level-retries", "3", "--stats", "0",
                "--drive-stop-on-upload-limit", "--drive-stop-on-download-limit" };
            var input = string.Join('\n', pending.Select(file => file.RelativePath)) + "\n";
            var result = await RetryAsync(args, cancellationToken, input, bytes =>
            {
                copied = Math.Max(copied, bytes);
                Report(MigrationPhase.Copying, Math.Min(plan.TotalBytes, alreadyVerified + copied), fresh.IdenticalFiles);
            }, () => Report(MigrationPhase.Retrying, alreadyVerified + copied, fresh.IdenticalFiles));
            result.RequireSuccess();
            copied = pending.Sum(file => file.Length);
        }
        (await RetryAsync(["mkdir", destination.Argument], cancellationToken)).RequireSuccess();
        foreach (var folder in fresh.DestinationDirectories)
            (await RetryAsync(["mkdir", RemoteLocation.Parse(folder).Argument], cancellationToken)).RequireSuccess();

        Report(MigrationPhase.Verifying, plan.TotalBytes);
        var afterSource = await ListAsync(source, false, cancellationToken);
        var afterDestination = await ListAsync(destination, false, cancellationToken);
        var issues = new List<PlanIssue>();
        var verified = 0;
        long verifiedBytes = 0;
        foreach (var file in plan.Files)
        {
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
        foreach (var folder in fresh.DestinationDirectories)
        {
            var relative = RemoteLocation.Parse(folder).Folder[(destination.Folder.Length == 0 ? 0 : destination.Folder.Length + 1)..];
            if (!afterDestination.TryGetValue(relative, out var target) || !target.IsDir)
                issues.Add(new(relative, "Destination folder was not verified."));
        }
        Report(issues.Count == 0 ? MigrationPhase.Completed : MigrationPhase.Unverified, plan.TotalBytes, verified);
        return new(verified, verifiedBytes, fresh.Request, BytesCopied: copied, VerificationIssues: issues, ProviderVerified: true);
    }

    private static bool SameSnapshot(PlannedFile a, PlannedFile b) =>
        a.RelativePath == b.RelativePath && a.SourcePath == b.SourcePath && a.DestinationPath == b.DestinationPath &&
        a.Length == b.Length && a.ModifiedUtc == b.ModifiedUtc && CommonHash(a.SourceHashes, b.SourceHashes) != "";

    private async Task<RcloneResponse> RetryAsync(IReadOnlyList<string> args, CancellationToken token,
        string? input = null, Action<long>? report = null, Action? retry = null)
    {
        for (var attempt = 0; ; attempt++)
        {
            var result = await runner.RunAsync(args, token, input, report);
            if (attempt == 3 || result.Failure is not (RcloneFailure.Transient or RcloneFailure.RateLimited)) return result;
            retry?.Invoke();
            var delay = result.RetryAfter ?? TimeSpan.FromSeconds(Math.Pow(2, attempt + 1));
            await Task.Delay(delay, token);
        }
    }

    private static string[] Split(string text) => text.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
    private static bool Matches(string patterns, string path) => Split(patterns).Any(pattern =>
        FileSystemName.MatchesSimpleExpression(pattern, pattern.Contains('/') ? path : path.Split('/')[^1], false));
}
