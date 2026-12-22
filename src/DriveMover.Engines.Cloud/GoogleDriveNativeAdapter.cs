using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using DriveMover.Application;
using DriveMover.Domain;

namespace DriveMover.Engines.Cloud;

/// <summary>
/// Direct Google Drive v3 REST adapter with create-only reserved object IDs,
/// paginated recursive folder walks, streaming byte-range media reads, and
/// 256 KiB-aligned resumable uploads with HTTP 308 range querying and recovery.
/// </summary>
public sealed class GoogleDriveNativeAdapter : ICloudProviderAdapter
{
    private const string ApiBase = "https://www.googleapis.com/drive/v3";
    private const string UploadBase = "https://www.googleapis.com/upload/drive/v3/files";
    private const string FolderMimeType = "application/vnd.google-apps.folder";
    public const int ResumableQuantumBytes = 256 * 1024;

    private readonly HttpClient _http;
    private readonly CloudProviderCapabilities _capabilities;

    public GoogleDriveNativeAdapter(HttpClient? httpClient = null, long maxSingleShotUploadBytes = ResumableQuantumBytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxSingleShotUploadBytes);
        _http = httpClient ?? CloudHttpHelpers.CreateDefaultHttpClient();
        _capabilities = new CloudProviderCapabilities(
            ResumableChunkAlignmentBytes: ResumableQuantumBytes,
            MaxSingleShotUploadBytes: maxSingleShotUploadBytes,
            SupportsResumableRangeRecovery: true,
            SupportsByteRangeDownload: true,
            SupportedHashes: ["sha256", "sha1", "md5"]);
    }

    public string ProviderId => "drive";
    public CloudProviderCapabilities Capabilities => _capabilities;

    public ICloudUploadSession CreateUploadSession(string expectedAccountBinding)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedAccountBinding);
        return new GoogleUploadSession(expectedAccountBinding);
    }

    public async Task<CloudAccountInfo> GetAccountAsync(CloudAccessToken token, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(token);
        using var response = await SendAuthenticatedAsync(
            HttpMethod.Get,
            $"{ApiBase}/about?fields=user(permissionId),storageQuota(limit,usage)",
            token,
            content: null,
            cancellationToken);
        await CloudHttpHelpers.RequireSuccessAsync(response, ProviderId, cancellationToken);

        using var json = CloudHttpHelpers.ParseJson(await response.Content.ReadAsStringAsync(cancellationToken));
        var root = json.RootElement;
        if (!root.TryGetProperty("user", out var user) ||
            user.ValueKind != JsonValueKind.Object ||
            !user.TryGetProperty("permissionId", out var permProp) ||
            permProp.ValueKind != JsonValueKind.String ||
            string.IsNullOrWhiteSpace(permProp.GetString()))
            throw new IOException($"Connection '{token.Config.Name}' account identity is unavailable. Authorize account information access and review the migration again.");

        var permissionId = permProp.GetString()!;
        long? totalBytes = null;
        long? usedBytes = null;
        long? freeBytes = null;
        if (root.TryGetProperty("storageQuota", out var quota) && quota.ValueKind == JsonValueKind.Object)
        {
            totalBytes = TryReadInt64(quota, "limit");
            usedBytes = TryReadInt64(quota, "usage");
            if (totalBytes is >= 0 && usedBytes is >= 0)
                freeBytes = Math.Max(0, totalBytes.Value - usedBytes.Value);
        }

        var binding = CloudAccountBinding.Compute(token.Config, permissionId);
        return new CloudAccountInfo(binding, freeBytes, totalBytes, usedBytes, StorageRestricted: false);
    }

    public async Task<Dictionary<string, CloudRemoteEntry>> ListRecursiveAsync(
        CloudAccessToken token,
        string rootFolder,
        bool allowMissingRoot,
        Action<int>? onDiscovered = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(token);
        onDiscovered?.Invoke(0);

        var rootParentId = ValidateGoogleId(token.Config.GoogleRootId);
        if (rootFolder.Length > 0)
        {
            var traversed = "";
            foreach (var segment in rootFolder.Split('/'))
            {
                traversed = traversed.Length == 0 ? segment : $"{traversed}/{segment}";
                var nextId = await TryFindSingleFolderAsync(rootParentId, segment, traversed, token, cancellationToken);
                if (nextId is null)
                {
                    if (allowMissingRoot) return new Dictionary<string, CloudRemoteEntry>(StringComparer.Ordinal);
                    throw new CloudTransportException(CloudFailureKind.Missing);
                }
                rootParentId = nextId;
            }
        }

        var result = new Dictionary<string, CloudRemoteEntry>(StringComparer.Ordinal);
        var queue = new Queue<(string FolderId, string Prefix)>();
        queue.Enqueue((rootParentId, ""));

        while (queue.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (folderId, prefix) = queue.Dequeue();
            var seenNames = new HashSet<string>(StringComparer.Ordinal);
            var query = $"'{folderId}' in parents and trashed = false";
            string? pageToken = null;

            do
            {
                var uri = $"{ApiBase}/files?q={Uri.EscapeDataString(query)}" +
                    "&fields=nextPageToken,incompleteSearch,files(id,name,mimeType,size,modifiedTime,md5Checksum,sha1Checksum,sha256Checksum)" +
                    "&pageSize=1000&supportsAllDrives=true&includeItemsFromAllDrives=true";
                if (!string.IsNullOrEmpty(pageToken))
                    uri += "&pageToken=" + Uri.EscapeDataString(pageToken);

                using var response = await SendAuthenticatedAsync(HttpMethod.Get, uri, token, content: null, cancellationToken);
                if (response.StatusCode == HttpStatusCode.NotFound && prefix.Length == 0 && allowMissingRoot)
                    return new Dictionary<string, CloudRemoteEntry>(StringComparer.Ordinal);

                await CloudHttpHelpers.RequireSuccessAsync(response, ProviderId, cancellationToken);
                using var json = CloudHttpHelpers.ParseJson(await response.Content.ReadAsStringAsync(cancellationToken));
                var root = json.RootElement;
                if (root.TryGetProperty("incompleteSearch", out var incomplete) &&
                    incomplete.ValueKind == JsonValueKind.True)
                    throw new CloudTransportException(CloudFailureKind.Transient, detail: "Google Drive returned an incomplete directory listing.");

                if (root.TryGetProperty("files", out var files) && files.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in files.EnumerateArray())
                    {
                        var id = ValidateGoogleId(item.GetProperty("id").GetString());
                        var name = item.TryGetProperty("name", out var nameProp) ? nameProp.GetString() : null;
                        ValidateEntryName(name);
                        var relativePath = prefix.Length == 0 ? name! : $"{prefix}/{name}";
                        if (!RemoteLocation.ValidRelative(relativePath))
                            throw new IOException("Remote contains a path that cannot be safely transferred.");
                        if (!seenNames.Add(name!))
                            throw new DuplicateCloudPathException(relativePath);

                        var mimeType = item.TryGetProperty("mimeType", out var mimeProp) ? mimeProp.GetString() ?? "" : "";
                        var modifiedUtc = TryReadUtc(item, "modifiedTime") ?? DateTime.UnixEpoch;

                        if (mimeType == FolderMimeType)
                        {
                            var dirEntry = new CloudRemoteEntry(
                                relativePath,
                                Size: 0,
                                ModifiedUtc: modifiedUtc,
                                IsDirectory: true,
                                Hashes: null,
                                MimeType: mimeType,
                                ObjectId: id,
                                IsNativeDocument: false);
                            if (!result.TryAdd(relativePath, dirEntry))
                                throw new DuplicateCloudPathException(relativePath);
                            queue.Enqueue((id, relativePath));
                        }
                        else
                        {
                            var isNativeDoc = mimeType.StartsWith("application/vnd.google-apps.", StringComparison.Ordinal);
                            var size = isNativeDoc ? -1L : TryReadInt64(item, "size") ?? -1L;
                            var hashes = ExtractHashes(item);
                            var fileEntry = new CloudRemoteEntry(
                                relativePath,
                                Size: size,
                                ModifiedUtc: modifiedUtc,
                                IsDirectory: false,
                                Hashes: hashes,
                                MimeType: mimeType,
                                ObjectId: id,
                                IsNativeDocument: isNativeDoc);
                            if (!result.TryAdd(relativePath, fileEntry))
                                throw new DuplicateCloudPathException(relativePath);
                        }
                    }
                }

                onDiscovered?.Invoke(result.Count);
                pageToken = root.TryGetProperty("nextPageToken", out var nextProp) && nextProp.ValueKind == JsonValueKind.String
                    ? nextProp.GetString()
                    : null;
            } while (!string.IsNullOrEmpty(pageToken));
        }

        onDiscovered?.Invoke(result.Count);
        return result;
    }

    public async Task EnsureDirectoriesAsync(
        ICloudUploadSession session,
        Func<bool, CancellationToken, Task<CloudAccessToken>> tokenProvider,
        IReadOnlyList<string> relativeFolders,
        int maxParallelism,
        Action onFolderPrepared,
        CancellationToken cancellationToken = default)
    {
        var googleSession = RequireGoogleSession(session);
        if (relativeFolders.Any(folder => !CloudPathSafety.CanPublishPath(folder) ||
            (folder.Length > 0 && !RemoteLocation.ValidRelative(folder))))
            throw new IOException("Invalid destination directory.");

        var requested = relativeFolders
            .GroupBy(folder => folder, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);

        var allPaths = new HashSet<string>(StringComparer.Ordinal);
        foreach (var folder in requested.Keys)
        {
            var current = folder;
            while (current.Length > 0 && allPaths.Add(current))
                current = ParentOf(current);
        }

        var token = await tokenProvider(false, cancellationToken);
        var resolved = new ConcurrentDictionary<string, string>(StringComparer.Ordinal);
        resolved[""] = ValidateGoogleId(token.Config.GoogleRootId);
        googleSession.RememberFolder("", resolved[""]);

        void NotifyCompleted(string path)
        {
            if (requested.TryGetValue(path, out var count))
                for (var i = 0; i < count; i++) onFolderPrepared();
        }

        NotifyCompleted("");
        var options = new ParallelOptions
        {
            MaxDegreeOfParallelism = Math.Clamp(maxParallelism, 1, 16),
            CancellationToken = cancellationToken
        };

        foreach (var level in allPaths.GroupBy(p => p.Count(c => c == '/')).OrderBy(g => g.Key))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var existing = new ConcurrentDictionary<string, string>(StringComparer.Ordinal);

            await Parallel.ForEachAsync(level.GroupBy(ParentOf), options, async (siblings, ct) =>
            {
                var parentId = resolved[siblings.Key];
                var siblingNames = siblings.Select(NameOf).ToArray();
                var found = await ExecuteWithTokenRetryAsync(tokenProvider,
                    (verifiedToken, innerCt) => FindChildFoldersAsync(parentId, siblingNames, verifiedToken, innerCt), ct);
                foreach (var path in siblings)
                    if (found.TryGetValue(NameOf(path), out var foundId))
                        existing[path] = foundId;
            });

            await Parallel.ForEachAsync(level, options, async (path, ct) =>
            {
                var parentPath = ParentOf(path);
                var parentId = resolved[parentPath];
                var folderName = NameOf(path);

                if (!existing.TryGetValue(path, out var folderId))
                {
                    string? reservedId = null;
                    folderId = await ExecuteWithTokenRetryAsync(tokenProvider, async (verifiedToken, innerCt) =>
                    {
                        if (parentPath.Length > 0 && await ResolvePathToFolderIdAsync(parentPath, verifiedToken, innerCt) != parentId)
                            throw new CloudTransportException(CloudFailureKind.Conflict);

                        reservedId ??= await ReserveObjectIdAsync(googleSession, verifiedToken, innerCt);
                        var body = new { id = reservedId, name = folderName, parents = new[] { parentId }, mimeType = FolderMimeType };
                        using var created = await SendAuthenticatedAsync(
                            HttpMethod.Post,
                            $"{ApiBase}/files?supportsAllDrives=true&fields=id",
                            verifiedToken,
                            JsonContent.Create(body),
                            innerCt);

                        if (created.StatusCode != HttpStatusCode.Conflict)
                            await CloudHttpHelpers.RequireSuccessAsync(created, ProviderId, innerCt);

                        var confirmed = await TryFindSingleFolderAsync(parentId, folderName, path, verifiedToken, innerCt)
                            ?? throw new CloudTransportException(CloudFailureKind.Transient);
                        if (confirmed != reservedId)
                            throw new CloudTransportException(CloudFailureKind.Conflict);
                        return confirmed;
                    }, ct);
                }

                resolved[path] = folderId;
                googleSession.RememberFolder(path, folderId);
                NotifyCompleted(path);
            });
        }
    }

    public async Task<Stream> OpenReadAsync(
        CloudAccessToken token,
        PlannedFile file,
        string sourceRemoteFolder,
        long byteOffset,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(token);
        ArgumentNullException.ThrowIfNull(file);
        ArgumentOutOfRangeException.ThrowIfNegative(byteOffset);

        if (file.Length == 0 || byteOffset == file.Length)
            return Stream.Null;

        var objectId = !string.IsNullOrEmpty(file.SourceObjectId)
            ? ValidateGoogleId(file.SourceObjectId)
            : await ResolvePathToFileIdAsync(sourceRemoteFolder, token, cancellationToken);

        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            $"{ApiBase}/files/{objectId}?alt=media&supportsAllDrives=true");
        request.Headers.Authorization = Bearer(token);
        if (byteOffset > 0)
            request.Headers.Range = new RangeHeaderValue(byteOffset, null);

        var response = await CloudHttpHelpers.SendPacedAsync(_http, request, cancellationToken);
        try
        {
            if (byteOffset > 0)
            {
                if (response.StatusCode != HttpStatusCode.PartialContent)
                {
                    if (response.IsSuccessStatusCode)
                        throw new CloudTransportException(CloudFailureKind.Transient, detail: "Provider ignored byte-range download header.");
                    throw await CloudHttpHelpers.ClassifyFailureAsync(response, ProviderId, cancellationToken);
                }
                if (response.Content.Headers.ContentRange is { } range)
                {
                    if (range.From is long from && from != byteOffset)
                        throw new CloudTransportException(CloudFailureKind.Integrity, detail: "Unexpected byte-range offset from Google Drive.");
                    if (range.Length is long total && total != file.Length)
                        throw new CloudTransportException(CloudFailureKind.Integrity, detail: "Source size changed during byte-range download.");
                }
            }
            else
            {
                await CloudHttpHelpers.RequireSuccessAsync(response, ProviderId, cancellationToken);
            }

            var expectedRemaining = file.Length - byteOffset;
            if (response.Content.Headers.ContentLength is long contentLength && contentLength != expectedRemaining)
                throw new CloudTransportException(CloudFailureKind.Integrity, detail: "Source size changed during transfer.");

            var networkStream = await response.Content.ReadAsStreamAsync(cancellationToken);
            return new ResponseDisposingStream(response, networkStream);
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }

    public async Task<CloudCommittedObject> UploadAsync(
        CloudUploadContext context,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        var googleSession = RequireGoogleSession(context.Session);
        if (!CloudPathSafety.CanPublishPath(context.DestinationRemoteFolder))
            throw new IOException("The reviewed destination path cannot be published safely.");

        var parentPath = ParentOf(context.DestinationRemoteFolder);
        var fileName = NameOf(context.DestinationRemoteFolder);
        if (fileName.Length == 0)
            throw new IOException("A destination filename is required.");

        var token = await context.TokenProvider(false, cancellationToken);
        var hadPriorId = googleSession.TryGetAssignedFileId(context.DestinationRemoteFolder, out var existingAssignedId);
        var parentId = await ResolveUploadParentAsync(googleSession, parentPath, token, forceLiveLookup: hadPriorId, cancellationToken);
        var objectId = hadPriorId
            ? existingAssignedId!
            : await AssignObjectIdForPathAsync(googleSession, context.DestinationRemoteFolder, token, cancellationToken);

        if (hadPriorId)
        {
            var alreadyCreated = await TryGetExistingCommittedObjectAsync(objectId, context.File, fileName, parentId, token, cancellationToken);
            if (alreadyCreated is not null)
            {
                context.OnProgress(context.File.Length);
                return alreadyCreated;
            }
        }

        var metadata = new
        {
            id = objectId,
            name = fileName,
            parents = new[] { parentId },
            mimeType = "application/octet-stream",
            modifiedTime = context.File.ModifiedUtc
        };

        // 1. Empty 0-byte file: verify source EOF first, then create metadata-only object.
        if (context.File.Length == 0)
        {
            await context.StreamChunksAsync((_, _, _, _) => Task.CompletedTask, cancellationToken);
            using var emptyResponse = await SendAuthenticatedAsync(
                HttpMethod.Post,
                $"{ApiBase}/files?supportsAllDrives=true&fields=id,size,md5Checksum,sha1Checksum,sha256Checksum",
                token,
                JsonContent.Create(metadata),
                cancellationToken);
            await CloudHttpHelpers.RequireSuccessAsync(emptyResponse, ProviderId, cancellationToken);
            return await ParseOrFetchCommittedObjectAsync(emptyResponse, objectId, 0, token, cancellationToken);
        }

        // 2. Single-shot multipart upload for small payloads within MaxSingleShotUploadBytes.
        if (context.File.Length <= _capabilities.MaxSingleShotUploadBytes &&
            context.File.Length <= context.ChunkSizeBytes)
        {
            CloudCommittedObject? committedSingle = null;
            await context.StreamChunksAsync(async (chunk, offset, isFinal, ct) =>
            {
                if (offset != 0 || !isFinal || chunk.Length != context.File.Length)
                    throw new InvalidOperationException("Single-shot multipart upload expected one complete payload chunk.");

                long sent = 0;
                using var multipart = new MultipartContent("related");
                multipart.Add(new StringContent(JsonSerializer.Serialize(metadata), Encoding.UTF8, "application/json"));
                multipart.Add(new TrackedSliceContent(chunk, slice =>
                {
                    sent += slice;
                    context.OnProgress(sent);
                }));

                var freshToken = token.IsExpiringSoon ? await context.TokenProvider(false, ct) : token;
                using var created = await SendAuthenticatedAsync(
                    HttpMethod.Post,
                    $"{UploadBase}?uploadType=multipart&supportsAllDrives=true&fields=id,size,md5Checksum,sha1Checksum,sha256Checksum",
                    freshToken,
                    multipart,
                    ct);
                await CloudHttpHelpers.RequireSuccessAsync(created, ProviderId, ct);
                committedSingle = await ParseOrFetchCommittedObjectAsync(created, objectId, context.File.Length, freshToken, ct);
            }, cancellationToken);

            return committedSingle ?? throw new CloudTransportException(CloudFailureKind.Transient);
        }

        // 3. Resumable 256 KiB-aligned chunked upload with HTTP 308 range querying and recovery.
        if (context.ChunkSizeBytes % ResumableQuantumBytes != 0)
            throw new ArgumentException("Google Drive resumable upload chunks must be a multiple of 256 KiB.");

        using var initRequest = new HttpRequestMessage(
            HttpMethod.Post,
            $"{UploadBase}?uploadType=resumable&supportsAllDrives=true&fields=id,size,md5Checksum,sha1Checksum,sha256Checksum");
        initRequest.Headers.Authorization = Bearer(token);
        initRequest.Headers.Add("X-Upload-Content-Type", "application/octet-stream");
        initRequest.Headers.Add("X-Upload-Content-Length", context.File.Length.ToString(CultureInfo.InvariantCulture));
        initRequest.Content = JsonContent.Create(metadata);

        using var initResponse = await CloudHttpHelpers.SendPacedAsync(_http, initRequest, cancellationToken);
        await CloudHttpHelpers.RequireSuccessAsync(initResponse, ProviderId, cancellationToken);
        var sessionUri = CloudHttpHelpers.ValidateHttpsUrl(
            initResponse.Headers.Location,
            "www.googleapis.com",
            "upload.googleapis.com");

        CloudCommittedObject? committedResumable = null;
        try
        {
            await context.StreamChunksAsync(async (chunk, chunkOffset, isFinal, ct) =>
            {
                if (!isFinal && chunk.Length % ResumableQuantumBytes != 0)
                    throw new ArgumentException("Intermediate Google Drive resumable chunks must align to 256 KiB.");

                var result = await SendResumableChunkWith308RecoveryAsync(
                    sessionUri,
                    objectId,
                    chunk,
                    chunkOffset,
                    context.File.Length,
                    isFinal,
                    context.TokenProvider,
                    context.OnProgress,
                    context.OnRetry,
                    ct);
                if (isFinal) committedResumable = result;
            }, cancellationToken);
        }
        catch (CloudTransportException ex) when (ex.Failure == CloudFailureKind.Integrity)
        {
            // Abort the uncommitted resumable session so tampered source data is never published.
            await TryAbortResumableSessionAsync(sessionUri, token);
            throw;
        }

        return committedResumable ?? throw new CloudTransportException(CloudFailureKind.Transient);
    }

    private async Task<CloudCommittedObject?> SendResumableChunkWith308RecoveryAsync(
        Uri sessionUri,
        string objectId,
        ReadOnlyMemory<byte> chunk,
        long chunkOffset,
        long totalLength,
        bool isFinalChunk,
        Func<bool, CancellationToken, Task<CloudAccessToken>> tokenProvider,
        Action<long> onProgress,
        Action onRetry,
        CancellationToken cancellationToken)
    {
        var chunkEndExclusive = chunkOffset + chunk.Length;
        var resumeFrom = chunkOffset;
        var forceRefresh = false;

        for (var attempt = 0; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            CloudAccessToken token;
            try
            {
                token = await tokenProvider(forceRefresh, cancellationToken);
                forceRefresh = false;

                var sliceOffsetInChunk = (int)(resumeFrom - chunkOffset);
                var slice = chunk[sliceOffsetInChunk..];
                var reportedBase = resumeFrom;
                long sentInSlice = 0;

                using var putRequest = new HttpRequestMessage(HttpMethod.Put, sessionUri);
                putRequest.Headers.Authorization = Bearer(token);
                var content = new TrackedSliceContent(slice, bytes =>
                {
                    sentInSlice += bytes;
                    onProgress(reportedBase + sentInSlice);
                });
                content.Headers.ContentRange = new ContentRangeHeaderValue(resumeFrom, chunkEndExclusive - 1, totalLength);
                putRequest.Content = content;

                using var response = await CloudHttpHelpers.SendPacedAsync(_http, putRequest, cancellationToken);
                if (isFinalChunk)
                {
                    if ((int)response.StatusCode == 308)
                    {
                        var committed = Parse308CommittedOffset(response);
                        if (committed >= resumeFrom && committed < chunkEndExclusive)
                        {
                            resumeFrom = committed;
                            throw new CloudTransportException(CloudFailureKind.Transient, detail: "Final resumable chunk remained incomplete.");
                        }
                        throw new CloudTransportException(CloudFailureKind.Transient);
                    }

                    await CloudHttpHelpers.RequireSuccessAsync(response, ProviderId, cancellationToken);
                    onProgress(totalLength);
                    return await ParseOrFetchCommittedObjectAsync(response, objectId, totalLength, token, cancellationToken);
                }

                if ((int)response.StatusCode != 308)
                    await CloudHttpHelpers.RequireSuccessAsync(response, ProviderId, cancellationToken);

                var acknowledged = Parse308CommittedOffset(response);
                if (acknowledged == chunkEndExclusive)
                {
                    onProgress(chunkEndExclusive);
                    return null;
                }

                if (acknowledged > resumeFrom && acknowledged < chunkEndExclusive)
                {
                    resumeFrom = acknowledged;
                    if (attempt < 4) continue;
                }

                throw new CloudTransportException(CloudFailureKind.Transient);
            }
            catch (CloudTransportException ex) when (attempt < 4 && ex.IsRetryable)
            {
                forceRefresh = ex.Failure == CloudFailureKind.Authentication;
                var delay = ex.RetryAfter ?? TimeSpan.FromMilliseconds(Math.Min(4000, 200 * Math.Pow(2, attempt)));
                TransferLimits.RetryAt = DateTimeOffset.UtcNow + delay;
                onRetry();
                if (delay > TimeSpan.Zero)
                    await Task.Delay(delay, cancellationToken);

                // Query Google's resumable session status (Content-Range: bytes */totalLength)
                // to recover exact committed byte offset without re-uploading acknowledged bytes.
                var statusToken = await tokenProvider(forceRefresh, cancellationToken);
                forceRefresh = false;
                var (completed, serverOffset) = await QueryResumableSessionAsync(
                    sessionUri, objectId, totalLength, statusToken, cancellationToken);

                if (completed is not null)
                {
                    onProgress(totalLength);
                    return completed;
                }

                if (serverOffset == chunkEndExclusive && !isFinalChunk)
                {
                    onProgress(chunkEndExclusive);
                    return null;
                }

                if (serverOffset >= chunkOffset && serverOffset < chunkEndExclusive)
                {
                    resumeFrom = serverOffset;
                    continue;
                }

                // Server rolled back prior to current chunk or session lost state; bubble up to outer retry.
                throw;
            }
        }
    }

    private async Task<(CloudCommittedObject? Completed, long CommittedOffset)> QueryResumableSessionAsync(
        Uri sessionUri,
        string objectId,
        long totalLength,
        CloudAccessToken token,
        CancellationToken cancellationToken)
    {
        using var statusRequest = new HttpRequestMessage(HttpMethod.Put, sessionUri);
        statusRequest.Headers.Authorization = Bearer(token);
        var empty = new ByteArrayContent([]);
        empty.Headers.ContentLength = 0;
        empty.Headers.ContentRange = new ContentRangeHeaderValue(totalLength);
        statusRequest.Content = empty;

        using var response = await CloudHttpHelpers.SendPacedAsync(_http, statusRequest, cancellationToken);
        if (response.IsSuccessStatusCode)
        {
            var committed = await ParseOrFetchCommittedObjectAsync(response, objectId, totalLength, token, cancellationToken);
            return (committed, totalLength);
        }

        if ((int)response.StatusCode == 308)
            return (null, Parse308CommittedOffset(response));

        throw await CloudHttpHelpers.ClassifyFailureAsync(response, ProviderId, cancellationToken);
    }

    private static long Parse308CommittedOffset(HttpResponseMessage response)
    {
        if (!response.Headers.TryGetValues("Range", out var values))
            return 0;

        var raw = values.FirstOrDefault();
        if (string.IsNullOrWhiteSpace(raw))
            return 0;

        // Expected format: "bytes=0-1048575"
        const string prefix = "bytes=0-";
        if (!raw.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
            !long.TryParse(raw.AsSpan(prefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var lastByte) ||
            lastByte < 0)
            throw new CloudTransportException(CloudFailureKind.Transient, detail: "Invalid HTTP 308 Range header from Google Drive.");

        return lastByte + 1;
    }

    private async Task TryAbortResumableSessionAsync(Uri sessionUri, CloudAccessToken token)
    {
        try
        {
            using var abort = new HttpRequestMessage(HttpMethod.Delete, sessionUri);
            abort.Headers.Authorization = Bearer(token);
            using var _ = await _http.SendAsync(abort, HttpCompletionOption.ResponseHeadersRead, CancellationToken.None);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or TaskCanceledException) { }
    }

    private async Task<CloudCommittedObject> ParseOrFetchCommittedObjectAsync(
        HttpResponseMessage response,
        string objectId,
        long expectedSize,
        CloudAccessToken token,
        CancellationToken cancellationToken)
    {
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!string.IsNullOrWhiteSpace(body))
        {
            using var json = CloudHttpHelpers.ParseJson(body);
            var hashes = ExtractHashes(json.RootElement);
            if (hashes is { Count: > 0 })
            {
                var size = TryReadInt64(json.RootElement, "size") ?? expectedSize;
                return new CloudCommittedObject(size, hashes, objectId);
            }
        }

        using var metadataResponse = await SendAuthenticatedAsync(
            HttpMethod.Get,
            $"{ApiBase}/files/{objectId}?supportsAllDrives=true&fields=id,size,md5Checksum,sha1Checksum,sha256Checksum",
            token,
            content: null,
            cancellationToken);
        await CloudHttpHelpers.RequireSuccessAsync(metadataResponse, ProviderId, cancellationToken);
        using var metaJson = CloudHttpHelpers.ParseJson(await metadataResponse.Content.ReadAsStringAsync(cancellationToken));
        var fetchedSize = TryReadInt64(metaJson.RootElement, "size") ?? expectedSize;
        var fetchedHashes = ExtractHashes(metaJson.RootElement) ?? new Dictionary<string, string>(StringComparer.Ordinal);
        return new CloudCommittedObject(fetchedSize, fetchedHashes, objectId);
    }

    private async Task<CloudCommittedObject?> TryGetExistingCommittedObjectAsync(
        string objectId,
        PlannedFile file,
        string expectedName,
        string expectedParentId,
        CloudAccessToken token,
        CancellationToken cancellationToken)
    {
        using var response = await SendAuthenticatedAsync(
            HttpMethod.Get,
            $"{ApiBase}/files/{objectId}?supportsAllDrives=true&fields=id,name,parents,size,md5Checksum,sha1Checksum,sha256Checksum,trashed",
            token,
            content: null,
            cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        await CloudHttpHelpers.RequireSuccessAsync(response, ProviderId, cancellationToken);

        using var json = CloudHttpHelpers.ParseJson(await response.Content.ReadAsStringAsync(cancellationToken));
        var item = json.RootElement;
        if (item.TryGetProperty("trashed", out var trashed) && trashed.ValueKind == JsonValueKind.True)
            throw new CloudTransportException(CloudFailureKind.Conflict);
        if (!item.TryGetProperty("name", out var storedName) || storedName.GetString() != expectedName ||
            !item.TryGetProperty("parents", out var parents) || parents.ValueKind != JsonValueKind.Array ||
            !parents.EnumerateArray().Any(p => p.GetString() == expectedParentId))
            throw new CloudTransportException(CloudFailureKind.Conflict);

        var length = TryReadInt64(item, "size");
        var hashes = ExtractHashes(item);
        if (length != file.Length || hashes is null || hashes.Count == 0)
            throw new CloudTransportException(CloudFailureKind.Conflict);
        if (file.SourceHashes is { Count: > 0 } && string.IsNullOrEmpty(CloudPathSafety.CommonHash(file.SourceHashes, hashes)))
            throw new CloudTransportException(CloudFailureKind.Conflict);

        return new CloudCommittedObject(length.Value, hashes, objectId);
    }

    private async Task<string> ResolveUploadParentAsync(
        GoogleUploadSession session,
        string folderPath,
        CloudAccessToken token,
        bool forceLiveLookup,
        CancellationToken cancellationToken)
    {
        var gate = session.ParentGate(folderPath);
        await gate.WaitAsync(cancellationToken);
        try
        {
            if (!forceLiveLookup && session.TryGetCachedFolder(folderPath, out var cachedId))
                return cachedId;

            var resolved = await ResolvePathToFolderIdAsync(folderPath, token, cancellationToken);
            session.RememberFolder(folderPath, resolved);
            return resolved;
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<string> ResolvePathToFolderIdAsync(string folderPath, CloudAccessToken token, CancellationToken cancellationToken)
    {
        var parentId = ValidateGoogleId(token.Config.GoogleRootId);
        if (folderPath.Length == 0 && parentId == "root")
        {
            using var rootResp = await SendAuthenticatedAsync(
                HttpMethod.Get,
                $"{ApiBase}/files/root?fields=id&supportsAllDrives=true",
                token,
                content: null,
                cancellationToken);
            await CloudHttpHelpers.RequireSuccessAsync(rootResp, ProviderId, cancellationToken);
            using var rootJson = CloudHttpHelpers.ParseJson(await rootResp.Content.ReadAsStringAsync(cancellationToken));
            return ValidateGoogleId(rootJson.RootElement.GetProperty("id").GetString());
        }

        if (folderPath.Length == 0) return parentId;
        var traversed = "";
        foreach (var segment in folderPath.Split('/'))
        {
            traversed = traversed.Length == 0 ? segment : $"{traversed}/{segment}";
            parentId = await TryFindSingleFolderAsync(parentId, segment, traversed, token, cancellationToken)
                ?? throw new CloudTransportException(CloudFailureKind.Missing);
        }
        return parentId;
    }

    private async Task<string> ResolvePathToFileIdAsync(string filePath, CloudAccessToken token, CancellationToken cancellationToken)
    {
        var parentPath = ParentOf(filePath);
        var fileName = NameOf(filePath);
        if (fileName.Length == 0) throw new CloudTransportException(CloudFailureKind.Missing);

        var parentId = await ResolvePathToFolderIdAsync(parentPath, token, cancellationToken);
        var escaped = EscapeQueryLiteral(fileName);
        var query = $"'{parentId}' in parents and name = '{escaped}' and trashed = false";
        using var response = await SendAuthenticatedAsync(
            HttpMethod.Get,
            $"{ApiBase}/files?q={Uri.EscapeDataString(query)}&fields=nextPageToken,files(id,mimeType)&pageSize=10&supportsAllDrives=true&includeItemsFromAllDrives=true",
            token,
            content: null,
            cancellationToken);
        await CloudHttpHelpers.RequireSuccessAsync(response, ProviderId, cancellationToken);
        using var json = CloudHttpHelpers.ParseJson(await response.Content.ReadAsStringAsync(cancellationToken));
        var files = json.RootElement.GetProperty("files");
        if (files.GetArrayLength() == 0) throw new CloudTransportException(CloudFailureKind.Missing);
        if (files.GetArrayLength() > 1 ||
            (json.RootElement.TryGetProperty("nextPageToken", out var next) && !string.IsNullOrEmpty(next.GetString())))
            throw new DuplicateCloudPathException(filePath);
        if (files[0].GetProperty("mimeType").GetString() == FolderMimeType)
            throw new CloudTransportException(CloudFailureKind.Conflict);
        return ValidateGoogleId(files[0].GetProperty("id").GetString());
    }

    private async Task<string?> TryFindSingleFolderAsync(
        string parentId,
        string segment,
        string pathForDiagnostics,
        CloudAccessToken token,
        CancellationToken cancellationToken)
    {
        var escaped = EscapeQueryLiteral(segment);
        var query = $"'{parentId}' in parents and name = '{escaped}' and trashed = false";
        using var response = await SendAuthenticatedAsync(
            HttpMethod.Get,
            $"{ApiBase}/files?q={Uri.EscapeDataString(query)}&fields=nextPageToken,files(id,mimeType)&pageSize=100&supportsAllDrives=true&includeItemsFromAllDrives=true",
            token,
            content: null,
            cancellationToken);
        await CloudHttpHelpers.RequireSuccessAsync(response, ProviderId, cancellationToken);
        using var json = CloudHttpHelpers.ParseJson(await response.Content.ReadAsStringAsync(cancellationToken));
        var files = json.RootElement.GetProperty("files");
        if (json.RootElement.TryGetProperty("nextPageToken", out var next) && !string.IsNullOrEmpty(next.GetString()))
            throw new DuplicateCloudPathException(pathForDiagnostics);
        if (files.GetArrayLength() == 0) return null;
        if (files.GetArrayLength() > 1)
            throw new DuplicateCloudPathException(pathForDiagnostics);
        if (files[0].GetProperty("mimeType").GetString() != FolderMimeType)
            throw new CloudTransportException(CloudFailureKind.Conflict);
        return ValidateGoogleId(files[0].GetProperty("id").GetString());
    }

    private async Task<Dictionary<string, string>> FindChildFoldersAsync(
        string parentId,
        IReadOnlyList<string> names,
        CloudAccessToken token,
        CancellationToken cancellationToken)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (names.Count == 1)
        {
            if (await TryFindSingleFolderAsync(parentId, names[0], names[0], token, cancellationToken) is { } singleId)
                result[names[0]] = singleId;
            return result;
        }

        var targetNames = names.ToHashSet(StringComparer.Ordinal);
        var query = $"'{parentId}' in parents and trashed = false";
        string? pageToken = null;
        do
        {
            var uri = $"{ApiBase}/files?q={Uri.EscapeDataString(query)}&fields=nextPageToken,incompleteSearch,files(id,name,mimeType)&pageSize=1000&supportsAllDrives=true&includeItemsFromAllDrives=true";
            if (!string.IsNullOrEmpty(pageToken))
                uri += "&pageToken=" + Uri.EscapeDataString(pageToken);

            using var response = await SendAuthenticatedAsync(HttpMethod.Get, uri, token, content: null, cancellationToken);
            await CloudHttpHelpers.RequireSuccessAsync(response, ProviderId, cancellationToken);
            using var json = CloudHttpHelpers.ParseJson(await response.Content.ReadAsStringAsync(cancellationToken));
            if (json.RootElement.TryGetProperty("incompleteSearch", out var incomplete) && incomplete.ValueKind == JsonValueKind.True)
                throw new CloudTransportException(CloudFailureKind.Transient);

            foreach (var item in json.RootElement.GetProperty("files").EnumerateArray())
            {
                var name = item.GetProperty("name").GetString();
                if (name is null || !targetNames.Contains(name)) continue;
                if (item.GetProperty("mimeType").GetString() != FolderMimeType ||
                    !result.TryAdd(name, ValidateGoogleId(item.GetProperty("id").GetString())))
                    throw new CloudTransportException(CloudFailureKind.Conflict);
            }

            pageToken = json.RootElement.TryGetProperty("nextPageToken", out var next) ? next.GetString() : null;
        } while (!string.IsNullOrEmpty(pageToken));

        return result;
    }

    private async Task<string> AssignObjectIdForPathAsync(
        GoogleUploadSession session,
        string destinationRemoteFolder,
        CloudAccessToken token,
        CancellationToken cancellationToken)
    {
        if (session.TryGetAssignedFileId(destinationRemoteFolder, out var existing))
            return existing!;
        var reserved = await ReserveObjectIdAsync(session, token, cancellationToken);
        return session.GetOrAssignFileId(destinationRemoteFolder, reserved);
    }

    private async Task<string> ReserveObjectIdAsync(
        GoogleUploadSession session,
        CloudAccessToken token,
        CancellationToken cancellationToken)
    {
        await session.IdGate.WaitAsync(cancellationToken);
        try
        {
            if (session.IdPool.Count == 0)
            {
                using var response = await SendAuthenticatedAsync(
                    HttpMethod.Get,
                    $"{ApiBase}/files/generateIds?count=32&space=drive&type=files",
                    token,
                    content: null,
                    cancellationToken);
                await CloudHttpHelpers.RequireSuccessAsync(response, ProviderId, cancellationToken);
                using var json = CloudHttpHelpers.ParseJson(await response.Content.ReadAsStringAsync(cancellationToken));
                var batch = json.RootElement.GetProperty("ids").EnumerateArray()
                    .Select(item => ValidateGoogleId(item.GetString()))
                    .ToArray();
                if (batch.Length is < 1 or > 32 || batch.Distinct(StringComparer.Ordinal).Count() != batch.Length)
                    throw new IOException("Provider returned an invalid Google ID reservation batch.");
                foreach (var id in batch)
                    session.IdPool.Enqueue(id);
            }
            return session.IdPool.Dequeue();
        }
        finally
        {
            session.IdGate.Release();
        }
    }

    private static async Task<T> ExecuteWithTokenRetryAsync<T>(
        Func<bool, CancellationToken, Task<CloudAccessToken>> tokenProvider,
        Func<CloudAccessToken, CancellationToken, Task<T>> action,
        CancellationToken cancellationToken)
    {
        var forceRefresh = false;
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                var token = await tokenProvider(forceRefresh, cancellationToken);
                return await action(token, cancellationToken);
            }
            catch (CloudTransportException ex) when (attempt < 3 && ex.IsRetryable)
            {
                forceRefresh = ex.Failure == CloudFailureKind.Authentication;
                var delay = ex.RetryAfter ?? TimeSpan.FromMilliseconds(Math.Min(4000, 200 * Math.Pow(2, attempt)));
                if (delay > TimeSpan.Zero)
                    await Task.Delay(delay, cancellationToken);
            }
        }
    }

    private async Task<HttpResponseMessage> SendAuthenticatedAsync(
        HttpMethod method,
        string uri,
        CloudAccessToken token,
        HttpContent? content,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, uri) { Content = content };
        request.Headers.Authorization = Bearer(token);
        return await CloudHttpHelpers.SendPacedAsync(_http, request, cancellationToken);
    }

    private static AuthenticationHeaderValue Bearer(CloudAccessToken token) => new("Bearer", token.AccessToken);

    private static GoogleUploadSession RequireGoogleSession(ICloudUploadSession session) =>
        session as GoogleUploadSession ?? throw new ArgumentException("Invalid upload session for Google Drive adapter.", nameof(session));

    private static string ValidateGoogleId(string? id) =>
        !string.IsNullOrEmpty(id) && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')
            ? id
            : throw new IOException("Provider returned an invalid Google Drive ID.");

    private static void ValidateEntryName(string? name)
    {
        if (string.IsNullOrEmpty(name) || name is "." or ".." || name.Any(c => char.IsControl(c) || c is '/' or '\\'))
            throw new IOException("Remote contains a path that cannot be safely transferred.");
    }

    private static string EscapeQueryLiteral(string value) =>
        value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("'", "\\'", StringComparison.Ordinal);

    private static string ParentOf(string path) => path.Contains('/') ? path[..path.LastIndexOf('/')] : "";
    private static string NameOf(string path) => path[(path.LastIndexOf('/') + 1)..];

    private static long? TryReadInt64(JsonElement element, string property)
    {
        if (!element.TryGetProperty(property, out var prop)) return null;
        if (prop.ValueKind == JsonValueKind.Number && prop.TryGetInt64(out var num)) return num;
        if (prop.ValueKind == JsonValueKind.String &&
            long.TryParse(prop.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
            return parsed;
        return null;
    }

    private static DateTime? TryReadUtc(JsonElement element, string property) =>
        element.TryGetProperty(property, out var prop) &&
        prop.ValueKind == JsonValueKind.String &&
        DateTimeOffset.TryParse(prop.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed)
            ? parsed.UtcDateTime
            : null;

    private static Dictionary<string, string>? ExtractHashes(JsonElement element)
    {
        Dictionary<string, string>? hashes = null;
        void AddIfPresent(string jsonField, string algorithm)
        {
            if (element.TryGetProperty(jsonField, out var val) &&
                val.ValueKind == JsonValueKind.String &&
                !string.IsNullOrWhiteSpace(val.GetString()))
            {
                hashes ??= new Dictionary<string, string>(StringComparer.Ordinal);
                hashes[algorithm] = val.GetString()!.ToLowerInvariant();
            }
        }
        AddIfPresent("sha256Checksum", "sha256");
        AddIfPresent("sha1Checksum", "sha1");
        AddIfPresent("md5Checksum", "md5");
        return hashes;
    }

    private sealed class GoogleUploadSession(string expectedAccountBinding) : ICloudUploadSession
    {
        private readonly ConcurrentDictionary<string, (string Id, long Timestamp)> _folders = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, string> _assignedFileIds = new(StringComparer.Ordinal);
        private readonly SemaphoreSlim[] _parentGates = Enumerable.Range(0, 32).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

        public string ExpectedAccountBinding { get; } = expectedAccountBinding;
        public SemaphoreSlim IdGate { get; } = new(1, 1);
        public Queue<string> IdPool { get; } = new();

        public SemaphoreSlim ParentGate(string folderPath) =>
            _parentGates[(uint)folderPath.GetHashCode(StringComparison.Ordinal) % _parentGates.Length];

        public void RememberFolder(string folderPath, string folderId) =>
            _folders[folderPath] = (folderId, Stopwatch.GetTimestamp());

        public bool TryGetCachedFolder(string folderPath, out string folderId)
        {
            if (_folders.TryGetValue(folderPath, out var entry) &&
                Stopwatch.GetElapsedTime(entry.Timestamp) < TimeSpan.FromSeconds(15))
            {
                folderId = entry.Id;
                return true;
            }
            folderId = "";
            return false;
        }

        public bool TryGetAssignedFileId(string destinationPath, out string? objectId) =>
            _assignedFileIds.TryGetValue(destinationPath, out objectId);

        public string GetOrAssignFileId(string destinationPath, string candidateId) =>
            _assignedFileIds.GetOrAdd(destinationPath, candidateId);

        public void Dispose()
        {
            IdGate.Dispose();
            foreach (var gate in _parentGates) gate.Dispose();
        }
    }
}
