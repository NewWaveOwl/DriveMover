using System.Security.Cryptography;
using System.Text.Json;
using DriveMover.Domain;

namespace DriveMover.Engines.Cloud;

public enum CloudFailureKind
{
    None,
    Missing,
    Authentication,
    RateLimited,
    Quota,
    Overdraft,
    Transient,
    Conflict,
    Integrity,
    Permanent
}

public sealed class CloudTransportException(
    CloudFailureKind failure,
    TimeSpan? retryAfter = null,
    string? detail = null,
    Exception? innerException = null)
    : IOException(BuildMessage(failure, detail), innerException)
{
    public CloudFailureKind Failure { get; } = failure;
    public TimeSpan? RetryAfter { get; } = retryAfter;
    public bool IsRetryable => Failure is CloudFailureKind.Transient or CloudFailureKind.RateLimited or CloudFailureKind.Authentication;
    public bool IsBlocking => Failure is CloudFailureKind.Authentication or CloudFailureKind.RateLimited or CloudFailureKind.Quota or CloudFailureKind.Overdraft;

    private static string BuildMessage(CloudFailureKind failure, string? detail)
    {
        var prefix = failure switch
        {
            CloudFailureKind.Missing => "Remote folder or object was not found.",
            CloudFailureKind.Authentication => "Cloud authorization failed or expired. Reconnect the cloud account.",
            CloudFailureKind.RateLimited => "Provider rate limit reached.",
            CloudFailureKind.Overdraft => "Yandex reports a storage restriction. Check available account space.",
            CloudFailureKind.Quota => "Cloud storage or daily transfer quota reached. Retry after quota is available.",
            CloudFailureKind.Transient => "Temporary cloud or network failure.",
            CloudFailureKind.Conflict => "The destination changed during publication. Existing cloud content was preserved.",
            CloudFailureKind.Integrity => "Streamed payload failed checksum or size verification.",
            _ => "Direct cloud transport could not complete the operation."
        };
        return string.IsNullOrWhiteSpace(detail) ? prefix : $"{prefix} {detail}";
    }
}

public sealed class DuplicateCloudPathException(string relativePath)
    : IOException("Remote contains duplicate paths. Resolve duplicate names before migration.")
{
    public string RelativePath { get; } = relativePath;
}

public sealed record CloudProviderCapabilities(
    int ResumableChunkAlignmentBytes,
    long MaxSingleShotUploadBytes,
    bool SupportsResumableRangeRecovery,
    bool SupportsByteRangeDownload,
    IReadOnlyList<string> SupportedHashes);

public sealed record CloudEndpointConfig(
    string Name,
    string Provider,
    string Scope = "",
    string RootFolderId = "",
    string TeamDriveId = "",
    bool AppFolder = false,
    string ClientId = "")
{
    public string GoogleRootId => RootFolderId.Length > 0 ? RootFolderId : TeamDriveId.Length > 0 ? TeamDriveId : "root";

    public void Validate()
    {
        if (!RemoteLocation.ValidName(Name))
            throw new IOException("Unsupported connection name or configuration.");
        if (Provider is not ("drive" or "yandex"))
            throw new IOException("Only Google Drive and Yandex Disk connections are supported.");
        if (Provider == "drive")
        {
            if (Scope is not ("" or "drive" or "drive.readonly" or "drive.file"))
                throw new IOException("Unsupported Google Drive scope.");
            foreach (var id in new[] { RootFolderId, TeamDriveId })
                if (id.Length > 0 && !id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
                    throw new IOException("Unsupported Google Drive root or shared-drive ID.");
        }
    }
}

public sealed record CloudAccessToken
{
    public CloudAccessToken(string accessToken, string tokenType, DateTimeOffset expiresAt, CloudEndpointConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        config.Validate();
        if (string.IsNullOrWhiteSpace(accessToken) || accessToken.Any(char.IsControl))
            throw new CloudTransportException(CloudFailureKind.Authentication);
        var normalizedType = string.IsNullOrEmpty(tokenType) ? "Bearer" : tokenType;
        if (!normalizedType.Equals("Bearer", StringComparison.OrdinalIgnoreCase) &&
            !normalizedType.Equals("OAuth", StringComparison.OrdinalIgnoreCase))
            throw new CloudTransportException(CloudFailureKind.Authentication);

        AccessToken = accessToken;
        TokenType = normalizedType;
        ExpiresAt = expiresAt;
        Config = config;
    }

    public string AccessToken { get; }
    public string TokenType { get; }
    public DateTimeOffset ExpiresAt { get; }
    public CloudEndpointConfig Config { get; }
    public bool IsExpiringSoon => ExpiresAt <= DateTimeOffset.UtcNow.AddMinutes(1);
}

public sealed record CloudAccountInfo(
    string AccountBinding,
    long? FreeBytes,
    long? TotalBytes = null,
    long? UsedBytes = null,
    bool StorageRestricted = false);

public static class CloudAccountBinding
{
    public static string Compute(CloudEndpointConfig config, string accountId, string? applicationRoot = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        if (string.IsNullOrWhiteSpace(accountId))
            throw new IOException($"Connection '{config.Name}' account identity is unavailable. Review the migration again.");

        // Keep exact structural parity with CloudPublisher account bindings so MCP grants
        // and reviewed plans bind identically across Rclone and native direct cloud engines.
        var payload = new
        {
            config.Provider,
            config.Name,
            config.Scope,
            Account = accountId,
            RootId = config.GoogleRootId,
            config.RootFolderId,
            config.TeamDriveId,
            config.AppFolder,
            config.ClientId,
            ApplicationRoot = applicationRoot
        };
        return Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(payload)));
    }
}

public sealed record CloudRemoteEntry(
    string RelativePath,
    long Size,
    DateTime ModifiedUtc,
    bool IsDirectory,
    IReadOnlyDictionary<string, string>? Hashes = null,
    string? MimeType = null,
    string? ObjectId = null,
    bool IsNativeDocument = false);

public sealed record CloudCommittedObject(
    long Size,
    IReadOnlyDictionary<string, string> Hashes,
    string? ObjectId = null);

public sealed record StreamedDigests(string Sha256, string Md5, string Sha1)
{
    public static StreamedDigests FromSpan(ReadOnlySpan<byte> data) => new(
        Convert.ToHexStringLower(SHA256.HashData(data)),
        Convert.ToHexStringLower(MD5.HashData(data)),
        Convert.ToHexStringLower(SHA1.HashData(data)));

    public string? Get(string algorithm) => algorithm.ToLowerInvariant() switch
    {
        "sha256" => Sha256,
        "md5" => Md5,
        "sha1" => Sha1,
        _ => null
    };

    public void VerifyMatches(IReadOnlyDictionary<string, string>? expectedHashes, string failureDetail)
    {
        if (expectedHashes is null) return;
        foreach (var (algorithm, expected) in expectedHashes)
        {
            if (string.IsNullOrWhiteSpace(expected)) continue;
            var actual = Get(algorithm);
            if (actual is not null && !actual.Equals(expected, StringComparison.OrdinalIgnoreCase))
                throw new CloudTransportException(CloudFailureKind.Integrity, detail: failureDetail);
        }
    }

    public void VerifyCommitted(CloudCommittedObject committed, long expectedLength)
    {
        ArgumentNullException.ThrowIfNull(committed);
        if (committed.Size != expectedLength)
            throw new CloudTransportException(CloudFailureKind.Integrity, detail: "Committed destination size did not match streamed length.");

        var verifiedAny = false;
        foreach (var (algorithm, providerValue) in committed.Hashes)
        {
            if (string.IsNullOrWhiteSpace(providerValue)) continue;
            var streamed = Get(algorithm);
            if (streamed is null) continue;
            if (!streamed.Equals(providerValue, StringComparison.OrdinalIgnoreCase))
                throw new CloudTransportException(CloudFailureKind.Integrity, detail: "Committed destination hash did not match streamed digest.");
            verifiedAny = true;
        }

        if (!verifiedAny)
            throw new CloudTransportException(CloudFailureKind.Integrity, detail: "Destination provider returned no verifiable hash.");
    }
}

public static class CloudPathSafety
{
    // Reject backend-encoded control/fullwidth characters that cannot be mapped unambiguously across cloud APIs.
    public static bool CanPublishPath(string path) =>
        !path.Any(c => c is '‛' or '\uFFFD' || c is >= '\u2400' and <= '\u2426' || c is >= '\uFF01' and <= '\uFF5E');

    public static string? CommonHash(IReadOnlyDictionary<string, string>? first, IReadOnlyDictionary<string, string>? second)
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
}

public interface ICloudAuthSource
{
    string Revision();
    IDisposable AcquireLease();
    Task<CloudEndpointConfig> GetEndpointAsync(string connectionName, CancellationToken cancellationToken = default);
    Task<CloudAccessToken> GetAccessTokenAsync(string connectionName, bool forceRefresh, CancellationToken cancellationToken = default);
}

public interface ICloudUploadSession : IDisposable
{
    string ExpectedAccountBinding { get; }
}

public delegate Task SendUploadChunkAsync(ReadOnlyMemory<byte> chunk, long offset, bool isFinalChunk, CancellationToken cancellationToken);

public sealed record CloudUploadContext(
    ICloudUploadSession Session,
    Func<bool, CancellationToken, Task<CloudAccessToken>> TokenProvider,
    PlannedFile File,
    string DestinationRemoteFolder,
    int ChunkSizeBytes,
    Action<long> OnProgress,
    Action OnRetry,
    ReadOnlyMemory<byte>? PrefetchedPayload,
    StreamedDigests? PrefetchedDigests,
    Func<SendUploadChunkAsync, CancellationToken, Task<StreamedDigests>> StreamChunksAsync);

public interface ICloudProviderAdapter
{
    string ProviderId { get; }
    CloudProviderCapabilities Capabilities { get; }
    ICloudUploadSession CreateUploadSession(string expectedAccountBinding);
    Task<CloudAccountInfo> GetAccountAsync(CloudAccessToken token, CancellationToken cancellationToken = default);
    Task<Dictionary<string, CloudRemoteEntry>> ListRecursiveAsync(
        CloudAccessToken token,
        string rootFolder,
        bool allowMissingRoot,
        Action<int>? onDiscovered = null,
        CancellationToken cancellationToken = default);
    Task EnsureDirectoriesAsync(
        ICloudUploadSession session,
        Func<bool, CancellationToken, Task<CloudAccessToken>> tokenProvider,
        IReadOnlyList<string> relativeFolders,
        int maxParallelism,
        Action onFolderPrepared,
        CancellationToken cancellationToken = default);
    Task<Stream> OpenReadAsync(
        CloudAccessToken token,
        PlannedFile file,
        string sourceRemoteFolder,
        long byteOffset,
        CancellationToken cancellationToken = default);
    Task<CloudCommittedObject> UploadAsync(
        CloudUploadContext context,
        CancellationToken cancellationToken = default);
}
