using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using DriveMover.Application;
using DriveMover.Domain;

namespace DriveMover.Engines.Cloud;

/// <summary>
/// Direct Yandex Disk v1 REST adapter supporting account UID + app_folder binding,
/// paginated recursive resource walks, create-only directory preparation, validated
/// signed HTTPS byte-range downloads, and create-only staged publication.
/// </summary>
public sealed class YandexDiskNativeAdapter : ICloudProviderAdapter
{
    private const string ApiBase = "https://cloud-api.yandex.net/v1/disk";
    private const int ListingPageSize = 1000;

    private readonly HttpClient _http;
    private readonly CloudProviderCapabilities _capabilities = new(
        ResumableChunkAlignmentBytes: 1,
        MaxSingleShotUploadBytes: long.MaxValue,
        SupportsResumableRangeRecovery: false,
        SupportsByteRangeDownload: true,
        SupportedHashes: ["sha256", "md5"]);

    public YandexDiskNativeAdapter(HttpClient? httpClient = null)
    {
        _http = httpClient ?? CloudHttpHelpers.CreateDefaultHttpClient();
    }

    public string ProviderId => "yandex";
    public CloudProviderCapabilities Capabilities => _capabilities;

    public ICloudUploadSession CreateUploadSession(string expectedAccountBinding)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedAccountBinding);
        return new YandexUploadSession(expectedAccountBinding);
    }

    public async Task<CloudAccountInfo> GetAccountAsync(CloudAccessToken token, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(token);
        using var response = await SendApiAsync(
            HttpMethod.Get,
            $"{ApiBase}?fields=user.uid,total_space,used_space",
            token,
            content: null,
            cancellationToken);
        await CloudHttpHelpers.RequireSuccessAsync(response, ProviderId, cancellationToken);

        using var json = CloudHttpHelpers.ParseJson(await response.Content.ReadAsStringAsync(cancellationToken));
        var root = json.RootElement;
        if (!root.TryGetProperty("user", out var user) ||
            user.ValueKind != JsonValueKind.Object ||
            !user.TryGetProperty("uid", out var uidProp))
            throw new IOException($"Connection '{token.Config.Name}' account identity is unavailable. Authorize account information access and review the migration again.");

        var uid = uidProp.ValueKind switch
        {
            JsonValueKind.String => uidProp.GetString(),
            JsonValueKind.Number => uidProp.GetRawText(),
            _ => null
        };
        if (string.IsNullOrWhiteSpace(uid))
            throw new IOException($"Connection '{token.Config.Name}' account identity is unavailable. Review the migration again.");

        long? totalSpace = root.TryGetProperty("total_space", out var totalProp) && totalProp.TryGetInt64(out var t) ? t : null;
        long? usedSpace = root.TryGetProperty("used_space", out var usedProp) && usedProp.TryGetInt64(out var u) ? u : null;
        var restricted = totalSpace is >= 0 && usedSpace is >= 0 && usedSpace.Value > totalSpace.Value;
        long? freeSpace = totalSpace is >= 0 && usedSpace is >= 0
            ? Math.Max(0, totalSpace.Value - usedSpace.Value)
            : null;

        string? applicationRoot = null;
        if (token.Config.AppFolder)
        {
            using var appRootResponse = await SendApiAsync(
                HttpMethod.Get,
                $"{ApiBase}/resources?path={Uri.EscapeDataString("app:/")}&fields=type,resource_id",
                token,
                content: null,
                cancellationToken);
            await CloudHttpHelpers.RequireSuccessAsync(appRootResponse, ProviderId, cancellationToken);
            using var appJson = CloudHttpHelpers.ParseJson(await appRootResponse.Content.ReadAsStringAsync(cancellationToken));
            var appElement = appJson.RootElement;
            if (appElement.TryGetProperty("type", out var kind) && kind.GetString() == "dir" &&
                appElement.TryGetProperty("resource_id", out var resId) && resId.ValueKind == JsonValueKind.String)
                applicationRoot = resId.GetString();
            if (string.IsNullOrWhiteSpace(applicationRoot))
                throw new IOException("Yandex application folder identity is unavailable. Review the connection before transferring.");
        }

        var binding = CloudAccountBinding.Compute(token.Config, uid, applicationRoot);
        return new CloudAccountInfo(binding, freeSpace, totalSpace, usedSpace, restricted);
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

        var result = new Dictionary<string, CloudRemoteEntry>(StringComparer.Ordinal);
        var rootApiPath = FormatNamespacePath(token.Config.AppFolder, rootFolder);
        var queue = new Queue<(string ApiPath, string RelativePrefix)>();
        queue.Enqueue((rootApiPath, ""));

        while (queue.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (apiPath, prefix) = queue.Dequeue();
            var offset = 0;

            while (true)
            {
                var uri = $"{ApiBase}/resources?path={Uri.EscapeDataString(apiPath)}" +
                    $"&limit={ListingPageSize.ToString(CultureInfo.InvariantCulture)}" +
                    $"&offset={offset.ToString(CultureInfo.InvariantCulture)}" +
                    "&fields=type,name,_embedded.total,_embedded.items(name,type,size,modified,mime_type,md5,sha256)";

                using var response = await SendApiAsync(HttpMethod.Get, uri, token, content: null, cancellationToken);
                if (response.StatusCode == HttpStatusCode.NotFound && prefix.Length == 0 && allowMissingRoot)
                    return new Dictionary<string, CloudRemoteEntry>(StringComparer.Ordinal);

                await CloudHttpHelpers.RequireSuccessAsync(response, ProviderId, cancellationToken);
                using var json = CloudHttpHelpers.ParseJson(await response.Content.ReadAsStringAsync(cancellationToken));
                var dir = json.RootElement;
                if (dir.TryGetProperty("type", out var rootType) && rootType.GetString() != "dir")
                    throw new CloudTransportException(CloudFailureKind.Conflict, detail: "Target path is a file instead of a folder.");

                if (!dir.TryGetProperty("_embedded", out var embedded) ||
                    embedded.ValueKind != JsonValueKind.Object ||
                    !embedded.TryGetProperty("items", out var items) ||
                    items.ValueKind != JsonValueKind.Array)
                    break;

                var pageCount = 0;
                foreach (var item in items.EnumerateArray())
                {
                    pageCount++;
                    var name = item.TryGetProperty("name", out var nameProp) ? nameProp.GetString() : null;
                    ValidateEntryName(name);
                    var relativePath = prefix.Length == 0 ? name! : $"{prefix}/{name}";
                    if (!RemoteLocation.ValidRelative(relativePath))
                        throw new IOException("Remote contains a path that cannot be safely transferred.");

                    var itemType = item.TryGetProperty("type", out var typeProp) ? typeProp.GetString() : null;
                    var modifiedUtc = TryReadUtc(item, "modified") ?? DateTime.UnixEpoch;

                    if (itemType == "dir")
                    {
                        var dirEntry = new CloudRemoteEntry(
                            relativePath,
                            Size: 0,
                            ModifiedUtc: modifiedUtc,
                            IsDirectory: true);
                        if (!result.TryAdd(relativePath, dirEntry))
                            throw new DuplicateCloudPathException(relativePath);
                        var childApiPath = apiPath.EndsWith('/') ? apiPath + name : $"{apiPath}/{name}";
                        queue.Enqueue((childApiPath, relativePath));
                    }
                    else if (itemType == "file")
                    {
                        var size = item.TryGetProperty("size", out var sizeProp) && sizeProp.TryGetInt64(out var s) ? s : -1L;
                        var mime = item.TryGetProperty("mime_type", out var mimeProp) ? mimeProp.GetString() : null;
                        var hashes = ExtractHashes(item);
                        var fileEntry = new CloudRemoteEntry(
                            relativePath,
                            Size: size,
                            ModifiedUtc: modifiedUtc,
                            IsDirectory: false,
                            Hashes: hashes,
                            MimeType: mime);
                        if (!result.TryAdd(relativePath, fileEntry))
                            throw new DuplicateCloudPathException(relativePath);
                    }
                }

                onDiscovered?.Invoke(result.Count);
                offset += pageCount;
                var total = embedded.TryGetProperty("total", out var totalProp) && totalProp.TryGetInt32(out var totalItems)
                    ? totalItems
                    : offset;
                if (pageCount == 0 || offset >= total)
                    break;
            }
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
        _ = RequireYandexSession(session);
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
            await Parallel.ForEachAsync(level, options, async (path, ct) =>
            {
                await ExecuteWithTokenRetryAsync(tokenProvider, async (verifiedToken, innerCt) =>
                {
                    var fullPath = FormatNamespacePath(verifiedToken.Config.AppFolder, path);
                    await EnsureSingleDirectoryAsync(fullPath, verifiedToken, innerCt);
                }, ct);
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

        var apiPath = FormatNamespacePath(token.Config.AppFolder, sourceRemoteFolder);
        using var linkResponse = await SendApiAsync(
            HttpMethod.Get,
            $"{ApiBase}/resources/download?path={Uri.EscapeDataString(apiPath)}",
            token,
            content: null,
            cancellationToken);
        await CloudHttpHelpers.RequireSuccessAsync(linkResponse, ProviderId, cancellationToken);

        using var linkJson = CloudHttpHelpers.ParseJson(await linkResponse.Content.ReadAsStringAsync(cancellationToken));
        var downloadHref = ValidateYandexTransferUrl(linkJson.RootElement.GetProperty("href").GetString());

        // Signed Yandex download URLs authenticate themselves; never attach account OAuth credentials.
        using var downloadRequest = new HttpRequestMessage(HttpMethod.Get, downloadHref);
        if (byteOffset > 0)
            downloadRequest.Headers.Range = new RangeHeaderValue(byteOffset, null);

        var response = await CloudHttpHelpers.SendPacedAsync(_http, downloadRequest, cancellationToken);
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
                        throw new CloudTransportException(CloudFailureKind.Integrity, detail: "Unexpected byte-range offset from Yandex Disk.");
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

            var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            return new ResponseDisposingStream(response, stream);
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
        var yandexSession = RequireYandexSession(context.Session);
        if (!CloudPathSafety.CanPublishPath(context.DestinationRemoteFolder))
            throw new IOException("The reviewed destination path cannot be published safely.");

        var parentFolder = ParentOf(context.DestinationRemoteFolder);
        var fileName = NameOf(context.DestinationRemoteFolder);
        if (fileName.Length == 0)
            throw new IOException("A destination filename is required.");

        var targetRemote = RemoteLocation.Parse(context.File.DestinationPath);
        var hadPriorStage = yandexSession.TryGetStageFolder(context.DestinationRemoteFolder, out var assignedStage);
        var stageRelative = hadPriorStage
            ? assignedStage!
            : yandexSession.GetOrAssignStageFolder(
                context.DestinationRemoteFolder,
                parentFolder.Length == 0
                    ? $".drivemover-{Guid.NewGuid():N}.partial"
                    : $"{parentFolder}/.drivemover-{Guid.NewGuid():N}.partial");

        var recoveryPath = (targetRemote with { Folder = stageRelative }).ToString();
        var token = await context.TokenProvider(false, cancellationToken);
        var stageApiPath = FormatNamespacePath(token.Config.AppFolder, stageRelative);
        var finalApiPath = FormatNamespacePath(token.Config.AppFolder, context.DestinationRemoteFolder);

        // On retry, check whether a prior attempt already published the final file or uploaded the stage.
        if (hadPriorStage)
        {
            var finalExisting = await TryGetMatchingResourceAsync(finalApiPath, context.File, token, requireHashes: true, cancellationToken);
            if (finalExisting is not null)
            {
                // If the stage file still exists too, another writer created finalApiPath concurrently.
                if (await TryGetMatchingResourceAsync(stageApiPath, context.File, token, requireHashes: false, cancellationToken) is not null)
                    throw new CloudTransportException(CloudFailureKind.Conflict);
                TransferLimits.ClearRecovery(recoveryPath);
                context.OnProgress(context.File.Length);
                return finalExisting;
            }
        }

        StreamedDigests? streamedDigests = null;
        var existingStage = hadPriorStage
            ? await TryGetMatchingResourceAsync(stageApiPath, context.File, token, requireHashes: true, cancellationToken)
            : null;

        if (existingStage is null)
        {
            TransferLimits.RecordRecovery(recoveryPath);
            using var uploadLinkResp = await SendApiAsync(
                HttpMethod.Get,
                $"{ApiBase}/resources/upload?path={Uri.EscapeDataString(stageApiPath)}&overwrite=false",
                token,
                content: null,
                cancellationToken);
            await CloudHttpHelpers.RequireSuccessAsync(uploadLinkResp, ProviderId, cancellationToken);

            using var uploadJson = CloudHttpHelpers.ParseJson(await uploadLinkResp.Content.ReadAsStringAsync(cancellationToken));
            var uploadHref = ValidateYandexTransferUrl(uploadJson.RootElement.GetProperty("href").GetString());
            var operationId = uploadJson.RootElement.TryGetProperty("operation_id", out var opProp) &&
                opProp.ValueKind == JsonValueKind.String
                ? opProp.GetString()
                : null;

            try
            {
                long sentBytes = 0;
                using var uploadContent = new YandexStreamingUploadContent(
                    context.File.Length,
                    async (networkStream, ct) =>
                    {
                        streamedDigests = await context.StreamChunksAsync(async (chunk, _, _, chunkCt) =>
                        {
                            await CloudHttpHelpers.WriteTrackedAsync(networkStream, chunk, slice =>
                            {
                                sentBytes += slice;
                                context.OnProgress(sentBytes);
                            }, chunkCt);
                        }, ct);
                    });

                // Signed upload URL authenticates itself; never attach OAuth header.
                using var putRequest = new HttpRequestMessage(HttpMethod.Put, uploadHref) { Content = uploadContent };
                using var putResponse = await CloudHttpHelpers.SendPacedAsync(_http, putRequest, cancellationToken);
                await CloudHttpHelpers.RequireSuccessAsync(putResponse, ProviderId, cancellationToken);
                token = token.IsExpiringSoon ? await context.TokenProvider(false, cancellationToken) : token;
                if (!string.IsNullOrWhiteSpace(operationId))
                {
                    await WaitOperationAsync(
                        new Uri($"{ApiBase}/operations/{Uri.EscapeDataString(operationId)}"),
                        token,
                        cancellationToken);
                }

                CloudCommittedObject? stagedMeta = null;
                for (var poll = 0; poll < 6; poll++)
                {
                    stagedMeta = await TryGetMatchingResourceAsync(stageApiPath, context.File, token, requireHashes: true, cancellationToken);
                    if (stagedMeta is not null) break;
                    await Task.Delay(TimeSpan.FromMilliseconds(250 * (poll + 1)), cancellationToken);
                }

                if (stagedMeta is null)
                    throw new CloudTransportException(CloudFailureKind.Transient, detail: $"Cloud staging file, if retained: {recoveryPath}");

                // Verify staged cloud checksum matches our in-flight streamed digest BEFORE moving to final path.
                streamedDigests?.VerifyCommitted(stagedMeta, context.File.Length);
                existingStage = stagedMeta;
            }
            catch (CloudTransportException ex) when (ex.Failure == CloudFailureKind.Integrity)
            {
                await TryDeleteStagingResourceAsync(stageApiPath, token);
                TransferLimits.ClearRecovery(recoveryPath);
                throw;
            }
        }

        // Atomic create-only move from stage to final path (overwrite=false).
        token = token.IsExpiringSoon ? await context.TokenProvider(false, cancellationToken) : token;
        try
        {
            await MoveStageToFinalAsync(stageApiPath, finalApiPath, token, cancellationToken);
        }
        catch (CloudTransportException ex)
        {
            throw new CloudTransportException(ex.Failure, ex.RetryAfter, $"Cloud staging file, if retained: {recoveryPath}", ex);
        }

        TransferLimits.ClearRecovery(recoveryPath);
        context.OnProgress(context.File.Length);

        var committedFinal = await TryGetMatchingResourceAsync(finalApiPath, context.File, token, requireHashes: true, cancellationToken)
            ?? existingStage;
        return committedFinal;
    }

    private async Task EnsureSingleDirectoryAsync(string apiPath, CloudAccessToken token, CancellationToken cancellationToken)
    {
        var uri = $"{ApiBase}/resources?path={Uri.EscapeDataString(apiPath)}";
        using var created = await SendApiAsync(HttpMethod.Put, uri, token, content: null, cancellationToken);
        if (created.StatusCode == HttpStatusCode.Conflict)
        {
            using var existing = await SendApiAsync(HttpMethod.Get, uri + "&fields=type", token, content: null, cancellationToken);
            await CloudHttpHelpers.RequireSuccessAsync(existing, ProviderId, cancellationToken);
            using var json = CloudHttpHelpers.ParseJson(await existing.Content.ReadAsStringAsync(cancellationToken));
            if (!json.RootElement.TryGetProperty("type", out var typeProp) || typeProp.GetString() != "dir")
                throw new CloudTransportException(CloudFailureKind.Conflict);
            return;
        }

        await CloudHttpHelpers.RequireSuccessAsync(created, ProviderId, cancellationToken);
    }

    private async Task<CloudCommittedObject?> TryGetMatchingResourceAsync(
        string apiPath,
        PlannedFile file,
        CloudAccessToken token,
        bool requireHashes,
        CancellationToken cancellationToken)
    {
        using var response = await SendApiAsync(
            HttpMethod.Get,
            $"{ApiBase}/resources?path={Uri.EscapeDataString(apiPath)}&fields=type,size,md5,sha256",
            token,
            content: null,
            cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        await CloudHttpHelpers.RequireSuccessAsync(response, ProviderId, cancellationToken);

        using var json = CloudHttpHelpers.ParseJson(await response.Content.ReadAsStringAsync(cancellationToken));
        var item = json.RootElement;
        if (!item.TryGetProperty("type", out var typeProp) || typeProp.GetString() != "file" ||
            !item.TryGetProperty("size", out var sizeProp) || !sizeProp.TryGetInt64(out var size) || size != file.Length)
            throw new CloudTransportException(CloudFailureKind.Conflict);

        var hashes = ExtractHashes(item);
        if (requireHashes && (hashes is null || hashes.Count == 0))
            return null;

        if (hashes is { Count: > 0 } && file.SourceHashes is { Count: > 0 })
        {
            var common = CloudPathSafety.CommonHash(file.SourceHashes, hashes);
            if (common == "")
                throw new CloudTransportException(CloudFailureKind.Integrity, detail: "Yandex Disk stored checksum did not match source digest.");
        }

        return new CloudCommittedObject(size, hashes ?? new Dictionary<string, string>(StringComparer.Ordinal));
    }

    private async Task MoveStageToFinalAsync(string stageApiPath, string finalApiPath, CloudAccessToken token, CancellationToken cancellationToken)
    {
        using var response = await SendApiAsync(
            HttpMethod.Post,
            $"{ApiBase}/resources/move?from={Uri.EscapeDataString(stageApiPath)}&path={Uri.EscapeDataString(finalApiPath)}&overwrite=false",
            token,
            content: null,
            cancellationToken);
        await CloudHttpHelpers.RequireSuccessAsync(response, ProviderId, cancellationToken);

        if (response.StatusCode == HttpStatusCode.Accepted)
        {
            using var json = CloudHttpHelpers.ParseJson(await response.Content.ReadAsStringAsync(cancellationToken));
            var opHref = CloudHttpHelpers.ValidateHttpsUrl(json.RootElement.GetProperty("href").GetString(), "cloud-api.yandex.net");
            if (!opHref.AbsolutePath.StartsWith("/v1/disk/operations/", StringComparison.Ordinal))
                throw new IOException("Provider returned an invalid Yandex Disk operation URL.");
            await WaitOperationAsync(opHref, token, cancellationToken);
        }
    }

    private async Task WaitOperationAsync(Uri operationUri, CloudAccessToken token, CancellationToken cancellationToken)
    {
        for (var poll = 0; poll < 300; poll++)
        {
            using var response = await SendApiAsync(HttpMethod.Get, operationUri.AbsoluteUri, token, content: null, cancellationToken);
            await CloudHttpHelpers.RequireSuccessAsync(response, ProviderId, cancellationToken);
            using var json = CloudHttpHelpers.ParseJson(await response.Content.ReadAsStringAsync(cancellationToken));
            var status = json.RootElement.TryGetProperty("status", out var statusProp) ? statusProp.GetString() : null;
            if (status == "success") return;
            if (status != "in-progress")
                throw new CloudTransportException(CloudFailureKind.Conflict);
            await Task.Delay(TimeSpan.FromMilliseconds(250), cancellationToken);
        }
        throw new CloudTransportException(CloudFailureKind.Transient);
    }

    private async Task TryDeleteStagingResourceAsync(string stageApiPath, CloudAccessToken token)
    {
        try
        {
            using var request = new HttpRequestMessage(
                HttpMethod.Delete,
                $"{ApiBase}/resources?path={Uri.EscapeDataString(stageApiPath)}&permanently=true");
            request.Headers.Authorization = OAuth(token);
            using var _ = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, CancellationToken.None);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or TaskCanceledException) { }
    }

    private static async Task ExecuteWithTokenRetryAsync(
        Func<bool, CancellationToken, Task<CloudAccessToken>> tokenProvider,
        Func<CloudAccessToken, CancellationToken, Task> action,
        CancellationToken cancellationToken)
    {
        var forceRefresh = false;
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                var token = await tokenProvider(forceRefresh, cancellationToken);
                await action(token, cancellationToken);
                return;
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

    private async Task<HttpResponseMessage> SendApiAsync(
        HttpMethod method,
        string uri,
        CloudAccessToken token,
        HttpContent? content,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, uri) { Content = content };
        request.Headers.Authorization = OAuth(token);
        return await CloudHttpHelpers.SendPacedAsync(_http, request, cancellationToken);
    }

    private static AuthenticationHeaderValue OAuth(CloudAccessToken token) => new("OAuth", token.AccessToken);

    private static Uri ValidateYandexTransferUrl(string? href) =>
        CloudHttpHelpers.ValidateHttpsUrl(href, ".yandex.net", ".yandex.ru", ".yandex.com");

    private static string FormatNamespacePath(bool appFolder, string relativeFolder) =>
        (appFolder ? "app:/" : "disk:/") + relativeFolder.TrimStart('/');

    private static YandexUploadSession RequireYandexSession(ICloudUploadSession session) =>
        session as YandexUploadSession ?? throw new ArgumentException("Invalid upload session for Yandex Disk adapter.", nameof(session));

    private static void ValidateEntryName(string? name)
    {
        if (string.IsNullOrEmpty(name) || name is "." or ".." || name.Any(c => char.IsControl(c) || c is '/' or '\\'))
            throw new IOException("Remote contains a path that cannot be safely transferred.");
    }

    private static string ParentOf(string path) => path.Contains('/') ? path[..path.LastIndexOf('/')] : "";
    private static string NameOf(string path) => path[(path.LastIndexOf('/') + 1)..];

    private static DateTime? TryReadUtc(JsonElement element, string property) =>
        element.TryGetProperty(property, out var prop) &&
        prop.ValueKind == JsonValueKind.String &&
        DateTimeOffset.TryParse(prop.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed)
            ? parsed.UtcDateTime
            : null;

    private static Dictionary<string, string>? ExtractHashes(JsonElement element)
    {
        Dictionary<string, string>? hashes = null;
        void AddIfPresent(string field)
        {
            if (element.TryGetProperty(field, out var val) &&
                val.ValueKind == JsonValueKind.String &&
                !string.IsNullOrWhiteSpace(val.GetString()))
            {
                hashes ??= new Dictionary<string, string>(StringComparer.Ordinal);
                hashes[field] = val.GetString()!.ToLowerInvariant();
            }
        }
        AddIfPresent("sha256");
        AddIfPresent("md5");
        return hashes;
    }

    private sealed class YandexUploadSession(string expectedAccountBinding) : ICloudUploadSession
    {
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _stageFolders = new(StringComparer.Ordinal);
        public string ExpectedAccountBinding { get; } = expectedAccountBinding;

        public bool TryGetStageFolder(string destinationPath, out string? stageRelative) =>
            _stageFolders.TryGetValue(destinationPath, out stageRelative);

        public string GetOrAssignStageFolder(string destinationPath, string candidateStage) =>
            _stageFolders.GetOrAdd(destinationPath, candidateStage);

        public void Dispose() { }
    }

    private sealed class YandexStreamingUploadContent : HttpContent
    {
        private readonly long _length;
        private readonly Func<Stream, CancellationToken, Task> _writeBody;

        public YandexStreamingUploadContent(long length, Func<Stream, CancellationToken, Task> writeBody)
        {
            _length = length;
            _writeBody = writeBody;
            Headers.ContentLength = length;
            Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            SerializeToStreamAsync(stream, context, CancellationToken.None);

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken) =>
            _writeBody(stream, cancellationToken);

        protected override bool TryComputeLength(out long length)
        {
            length = _length;
            return true;
        }
    }
}
