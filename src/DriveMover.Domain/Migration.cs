namespace DriveMover.Domain;

public enum EnginePreference { Automatic, Native, Rclone, DirectCloud }
public enum MigrationPhase { Scanning, Copying, Verifying, Completed, Paused, Failed, Retrying, Unverified, Blocked, Queued, Pausing, Stopping, Stopped }
public enum MigrationAction { Copy, MoveAfterVerification }
public enum ConflictPolicy { VerifyOrFail, KeepBoth, ReplaceApproved }
public enum FileDisposition { Copy, Identical, Rename, Replace, Conflict }

public sealed record StorageEndpoint(string Name, string Path, string Provider, string Initials, bool IsMountedCloud, bool IsDirectCloud = false)
{
    public string ConnectionDescription => IsDirectCloud ? "Direct cloud · API" : IsMountedCloud ? "Mounted · visible files only" : "Local folder";
}

public sealed record MigrationFilter(
    string Include = "",
    string Exclude = "",
    string Extensions = "",
    long? MinimumBytes = null,
    long? MaximumBytes = null);

public sealed record MigrationRequest(
    string SourcePath,
    string DestinationPath,
    int BufferMiB = 64,
    bool ZeroLocalFileCopies = false,
    EnginePreference Engine = EnginePreference.Automatic,
    MigrationAction Action = MigrationAction.Copy,
    ConflictPolicy ConflictPolicy = ConflictPolicy.VerifyOrFail,
    MigrationFilter? Filter = null,
    int ParallelTransfers = 1,
    int MemoryBudgetMiB = 256,
    IReadOnlyList<string>? SelectedRelativePaths = null,
    int BandwidthLimitMiB = 0,
    int ApiRequestsPerSecond = 0,
    string? StagingDirectory = null,
    int StagingBudgetMiB = 0);

public sealed record PlannedFile(
    string RelativePath,
    string SourcePath,
    string DestinationPath,
    long Length,
    DateTime ModifiedUtc,
    FileDisposition Disposition,
    string? DestinationHash = null,
    IReadOnlyDictionary<string, string>? SourceHashes = null)
{
    // Only a freshly bound listing may provide the object ID for a direct read.
    [System.Text.Json.Serialization.JsonIgnore]
    public string? SourceObjectId { get; init; }
}

public sealed record PlanIssue(string Path, string Message, bool IsBlocking = true);

public sealed record MigrationPlan(
    MigrationRequest Request,
    IReadOnlyList<PlannedFile> Files,
    IReadOnlyList<string> DestinationDirectories,
    IReadOnlyList<PlanIssue> Issues,
    int SkippedEntries,
    long? AvailableBytes,
    int EffectiveParallelTransfers,
    string? ConnectionRevision = null,
    string? DestinationAccountBinding = null,
    string? SourceAccountBinding = null,
    int? SourceListingEntries = null,
    int? DestinationListingEntries = null,
    int? ProjectedDestinationListingEntries = null)
{
    public long TotalBytes => Files.Sum(file => file.Length);
    public long TransferBytes => Files.Where(file => file.Disposition != FileDisposition.Identical).Sum(file => file.Length);
    public int IdenticalFiles => Files.Count(file => file.Disposition == FileDisposition.Identical);
    public int Conflicts => Files.Count(file => file.Disposition == FileDisposition.Conflict);
    public bool CanStart => Issues.All(issue => !issue.IsBlocking) && Conflicts == 0;
    [System.Text.Json.Serialization.JsonIgnore]
    public int ReviewedSourceEntries => SourceListingEntries ?? Files.Count + DestinationDirectories.Count + SkippedEntries;
}

public enum MigrationInspectionStage { ListingSource, ListingDestination, CheckingEntries, PreparingFolders, VerifyingFiles, VerifyingFolders }

public sealed record MigrationInspectionProgress(MigrationInspectionStage Stage, int Processed, int? Total = null,
    int? EstimatedTotal = null)
{
    // A listing can grow after review. Once the prior count is reached, the
    // remaining total is unknown until the current provider listing finishes.
    [System.Text.Json.Serialization.JsonIgnore]
    public int? DisplayTotal => Total ?? (EstimatedTotal > Processed ? EstimatedTotal : null);
}

public sealed record MigrationProgress(
    MigrationPhase Phase,
    long TotalBytes,
    long TransferredBytes,
    int TotalFiles,
    int VerifiedFiles,
    string? CurrentFile = null,
    long? ActualBytesCopied = null,
    long? VerifiedBytes = null,
    long? SentBytes = null,
    DateTimeOffset? RetryAt = null,
    int RetryCount = 0,
    long ThrottleWaits = 0,
    MigrationInspectionProgress? Inspection = null,
    int PublishedFiles = 0, double ApiWaitSeconds = 0, bool SourceStorageRestricted = false)
{
    public double Percent => TotalBytes == 0
        ? (Phase == MigrationPhase.Completed ? 100 : 0)
        : Math.Clamp(100d * TransferredBytes / TotalBytes, 0, 100);
}

public sealed record VerifiedFile(string SourcePath, string DestinationPath, long Length,
    DateTime SourceModifiedUtc, string Sha256);

public sealed record MigrationResult(int FilesVerified, long BytesVerified,
    MigrationRequest? Request = null, IReadOnlyList<VerifiedFile>? VerifiedItems = null, long? BytesCopied = null,
    IReadOnlyList<PlanIssue>? VerificationIssues = null, bool ProviderVerified = false);

public sealed record CleanupResult(int DeletedFiles, int AlreadyAbsentFiles, IReadOnlyList<PlanIssue> Issues);
