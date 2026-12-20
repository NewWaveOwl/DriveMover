namespace DriveMover.Domain;

public enum EnginePreference { Automatic, Native, Rclone }
public enum MigrationPhase { Scanning, Copying, Verifying, Completed, Paused, Failed }

public sealed record StorageEndpoint(string Name, string Path, string Provider, string Initials, bool IsMountedCloud)
{
    public string ConnectionDescription => IsMountedCloud ? "Detected · mounted drive" : "Local folder";
}

public sealed record MigrationRequest(
    string SourcePath,
    string DestinationPath,
    int BufferMiB = 64,
    bool ZeroLocalFileCopies = false,
    EnginePreference Engine = EnginePreference.Automatic);

public sealed record MigrationProgress(
    MigrationPhase Phase,
    long TotalBytes,
    long TransferredBytes,
    int TotalFiles,
    int VerifiedFiles,
    string? CurrentFile = null)
{
    public double Percent => TotalBytes == 0
        ? (Phase == MigrationPhase.Completed ? 100 : 0)
        : Math.Clamp(100d * TransferredBytes / TotalBytes, 0, 100);
}

public sealed record MigrationResult(int FilesVerified, long BytesVerified);
