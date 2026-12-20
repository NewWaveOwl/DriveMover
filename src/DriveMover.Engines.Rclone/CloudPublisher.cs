using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Collections.Concurrent;
using DriveMover.Domain;

namespace DriveMover.Engines.Rclone;

public interface ICloudPublisher
{
    Task PublishAsync(CloudConnection destination, PlannedFile file, int chunkMiB,
        Action<long> progress, Action retrying, CancellationToken token);
}

/// <summary>Provider create-only publication; Rclone reads the source through a bounded pipe.</summary>
public sealed class CloudPublisher(IRcloneRunner runner, CloudConnections connections, HttpClient? transport = null) : ICloudPublisher
{
    private static readonly HttpClient DefaultTransport = new(new HttpClientHandler { AllowAutoRedirect = false })
        { Timeout = Timeout.InfiniteTimeSpan };
    private HttpClient Http => transport ?? DefaultTransport;
    private const string GoogleApi = "https://www.googleapis.com/drive/v3";
    private const string GoogleUpload = "https://www.googleapis.com/upload/drive/v3/files";
    private const string YandexApi = "https://cloud-api.yandex.net/v1/disk";
    private readonly SemaphoreSlim _credentialGate = new(1, 1);
    private readonly ConcurrentDictionary<(string Name, string Revision), CloudAccess> _credentials = new();

    // These characters can represent backend-specific encoded filenames. Publication must not
    // guess how to translate them into a different provider's path syntax.
    public static bool CanPublishPath(string path) =>
        !path.Any(c => c is '‛' or '\uFFFD' || c is >= '\u2400' and <= '\u2426' || c is >= '\uFF01' and <= '\uFF5E');

    public async Task PublishAsync(CloudConnection destination, PlannedFile file, int chunkMiB,
        Action<long> progress, Action retrying, CancellationToken token)
    {
        var source = RemoteLocation.Parse(file.SourcePath);
        var target = RemoteLocation.Parse(file.DestinationPath);
        if (target.Name != destination.Name || !CanPublishPath(target.Folder))
            throw new IOException("The reviewed destination path cannot be published safely.");
        var parent = target.Folder.Contains('/') ? target.Folder[..target.Folder.LastIndexOf('/')] : "";
        var name = target.Folder[(target.Folder.LastIndexOf('/') + 1)..];
        if (name.Length == 0) throw new IOException("A destination filename is required.");
        string? googleId = null;
        string? googleParent = null;
        var stageName = $".drivemover-{Guid.NewGuid():N}.partial";
        var stageFolder = parent.Length == 0 ? stageName : $"{parent}/{stageName}";
        var stageUploaded = false;
        var revision = connections.Revision();

        for (var attempt = 0; ; attempt++)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                var access = await GetAccessAsync(destination, revision, token);

                if (destination.Provider == "drive")
                {
                    googleParent ??= await GoogleParentAsync(parent, access, token);
                    googleId ??= await GenerateGoogleIdAsync(access, token);
                    if (attempt > 0 && await GoogleAlreadyCreatedAsync(googleId, file, name, googleParent, access, token)) { progress(file.Length); return; }
                    await UploadGoogleAsync(source, file, name, googleParent, googleId, access, chunkMiB, progress, token);
                }
                else if (destination.Provider == "yandex")
                {
                    var prefix = access.AppFolder ? "app:/" : "disk:/";
                    var stage = prefix + stageFolder;
                    var final = prefix + target.Folder;
                    if (attempt > 0 && await YandexMatchesAsync(final, file, access, token))
                    {
                        // A successful move consumes the staging file. If it still exists,
                        // a different client may have created an identical destination.
                        if (await YandexMatchesAsync(stage, file, access, token)) throw new RcloneException(RcloneFailure.Conflict);
                        progress(file.Length);
                        return;
                    }
                    if (attempt > 0 && await YandexMatchesAsync(stage, file, access, token)) stageUploaded = true;
                    if (!stageUploaded)
                    {
                        await UploadYandexStageAsync(source, file, stage, access, chunkMiB, progress, token);
                        stageUploaded = true;
                    }
                    await MoveYandexAsync(stage, final, access, token);
                }
                else throw new NotSupportedException("No create-only publication method for this provider.");
                return;
            }
            catch (RcloneException ex) when (attempt < 3 && ex.Failure is RcloneFailure.Transient or RcloneFailure.RateLimited or RcloneFailure.Authentication)
            {
                if (ex.Failure == RcloneFailure.Authentication) _credentials.TryRemove((destination.Name, revision), out _);
                retrying();
                await Task.Delay(ex.RetryAfter ?? TimeSpan.FromSeconds(Math.Pow(2, attempt + 1)), token);
            }
            catch (RcloneException ex) when (destination.Provider == "yandex")
            {
                throw new RcloneException(ex.Failure, ex.RetryAfter, $"Cloud staging file, if retained: {new RemoteLocation(target.Name, stageFolder)}");
            }
        }
    }

    private async Task<CloudAccess> GetAccessAsync(CloudConnection destination, string revision, CancellationToken token)
    {
        var key = (destination.Name, revision);
        if (_credentials.TryGetValue(key, out var cached) && cached.ExpiresAt > DateTimeOffset.UtcNow.AddMinutes(1)) return cached;
        await _credentialGate.WaitAsync(token);
        try
        {
            if (_credentials.TryGetValue(key, out cached) && cached.ExpiresAt > DateTimeOffset.UtcNow.AddMinutes(1)) return cached;
            foreach (var existing in _credentials.Keys.Where(key => key.Revision != revision)) _credentials.TryRemove(existing, out _);
            // Rclone owns refresh. A quota query may be unavailable for an app-folder scope,
            // so a normal root listing is also sufficient to open the authorized backend.
            var root = new RemoteLocation(destination.Name, "").Argument;
            var refreshed = await runner.RunAsync(["about", root, "--json"], token);
            if (refreshed.Failure is RcloneFailure.Permanent or RcloneFailure.Authentication or RcloneFailure.Missing)
                refreshed = await runner.RunAsync(["lsjson", root, "--max-depth", "1"], token);
            refreshed.RequireSuccess();
            var access = await connections.AccessAsync(destination, token);
            _credentials[key] = access;
            return access;
        }
        finally { _credentialGate.Release(); }
    }

    private async Task<string> GoogleParentAsync(string folder, CloudAccess access, CancellationToken token)
    {
        var parent = ValidateGoogleId(access.RootId);
        if (folder.Length == 0 && parent == "root")
        {
            using var root = await SendAsync(HttpMethod.Get, $"{GoogleApi}/files/root?fields=id&supportsAllDrives=true", access, null, token);
            await RequireAsync(root, token);
            using var metadata = Parse(await root.Content.ReadAsStringAsync(token));
            return ValidateGoogleId(metadata.RootElement.GetProperty("id").GetString());
        }
        if (folder.Length == 0) return parent;
        foreach (var segment in folder.Split('/'))
        {
            var escaped = segment.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("'", "\\'", StringComparison.Ordinal);
            var query = $"'{parent}' in parents and name = '{escaped}' and trashed = false";
            using var response = await SendAsync(HttpMethod.Get,
                $"{GoogleApi}/files?q={Uri.EscapeDataString(query)}&fields=nextPageToken,files(id,mimeType)&pageSize=100&supportsAllDrives=true&includeItemsFromAllDrives=true",
                access, null, token);
            await RequireAsync(response, token);
            using var json = Parse(await response.Content.ReadAsStringAsync(token));
            var files = json.RootElement.GetProperty("files");
            if (files.GetArrayLength() == 0) throw new RcloneException(RcloneFailure.Missing);
            if (files.GetArrayLength() != 1 || (json.RootElement.TryGetProperty("nextPageToken", out var next) && !string.IsNullOrEmpty(next.GetString())) ||
                files[0].GetProperty("mimeType").GetString() != "application/vnd.google-apps.folder")
                throw new RcloneException(RcloneFailure.Conflict);
            parent = ValidateGoogleId(files[0].GetProperty("id").GetString());
        }
        return parent;
    }

    private static string ValidateGoogleId(string? id) =>
        !string.IsNullOrEmpty(id) && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')
            ? id : throw new IOException("Provider returned an invalid Google Drive ID.");

    private async Task<string> GenerateGoogleIdAsync(CloudAccess access, CancellationToken token)
    {
        using var response = await SendAsync(HttpMethod.Get, $"{GoogleApi}/files/generateIds?count=1&space=drive&type=files", access, null, token);
        await RequireAsync(response, token);
        using var json = Parse(await response.Content.ReadAsStringAsync(token));
        return ValidateGoogleId(json.RootElement.GetProperty("ids")[0].GetString());
    }

    private async Task<bool> GoogleAlreadyCreatedAsync(string id, PlannedFile file, string name, string parent,
        CloudAccess access, CancellationToken token)
    {
        using var response = await SendAsync(HttpMethod.Get,
            $"{GoogleApi}/files/{id}?supportsAllDrives=true&fields=id,name,parents,size,md5Checksum,sha1Checksum,sha256Checksum,trashed", access, null, token);
        if (response.StatusCode == HttpStatusCode.NotFound) return false;
        await RequireAsync(response, token);
        using var json = Parse(await response.Content.ReadAsStringAsync(token));
        var item = json.RootElement;
        if (item.TryGetProperty("trashed", out var trashed) && trashed.GetBoolean())
            throw new RcloneException(RcloneFailure.Conflict);
        if (!item.TryGetProperty("name", out var storedName) || storedName.GetString() != name ||
            !item.TryGetProperty("parents", out var parents) || !parents.EnumerateArray().Any(value => value.GetString() == parent))
            throw new RcloneException(RcloneFailure.Conflict);
        if (!item.TryGetProperty("size", out var size) || !long.TryParse(size.GetString(), out var length) || length != file.Length ||
            MatchingHash(file, item, ("md5", "md5Checksum"), ("sha1", "sha1Checksum"), ("sha256", "sha256Checksum")) != true)
            throw new RcloneException(RcloneFailure.Conflict);
        return true;
    }

    private async Task UploadGoogleAsync(RemoteLocation source, PlannedFile file, string name, string parent, string id,
        CloudAccess access, int chunkMiB, Action<long> progress, CancellationToken token)
    {
        var metadata = new { id, name, parents = new[] { parent }, mimeType = "application/octet-stream", modifiedTime = file.ModifiedUtc };
        if (file.Length == 0)
        {
            await runner.ReadFileAsync(source, async (stream, ct) => await RequireEofAsync(stream, ct), token);
            using var empty = await SendAsync(HttpMethod.Post, $"{GoogleApi}/files?supportsAllDrives=true&fields=id", access,
                JsonContent.Create(metadata), token);
            await RequireAsync(empty, token);
            return;
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, $"{GoogleUpload}?uploadType=resumable&supportsAllDrives=true&fields=id");
        request.Headers.Authorization = Bearer(access);
        request.Headers.Add("X-Upload-Content-Type", "application/octet-stream");
        request.Headers.Add("X-Upload-Content-Length", file.Length.ToString(System.Globalization.CultureInfo.InvariantCulture));
        request.Content = JsonContent.Create(metadata);
        using var initialized = await SendAsync(request, token);
        await RequireAsync(initialized, token);
        var session = ValidateLink(initialized.Headers.Location, "www.googleapis.com", "upload.googleapis.com");

        await runner.ReadFileAsync(source, async (stream, ct) =>
        {
            var buffer = new byte[chunkMiB * 1024 * 1024];
            long offset = 0;
            while (offset < file.Length)
            {
                var size = (int)Math.Min(buffer.Length, file.Length - offset);
                await stream.ReadExactlyAsync(buffer.AsMemory(0, size), ct);
                if (offset + size == file.Length) await RequireEofAsync(stream, ct);
                using var content = new ByteArrayContent(buffer, 0, size);
                content.Headers.ContentType = new("application/octet-stream");
                content.Headers.ContentRange = new ContentRangeHeaderValue(offset, offset + size - 1, file.Length);
                using var uploaded = await SendAsync(HttpMethod.Put, session.AbsoluteUri, access, content, ct);
                offset += size;
                if (offset == file.Length) await RequireAsync(uploaded, ct);
                else if ((int)uploaded.StatusCode != 308 ||
                    !uploaded.Headers.TryGetValues("Range", out var range) ||
                    range.SingleOrDefault() != $"bytes=0-{offset - 1}")
                    throw new RcloneException(RcloneFailure.Transient);
                progress(offset);
            }
        }, token);
    }

    private async Task UploadYandexStageAsync(RemoteLocation source, PlannedFile file, string stage,
        CloudAccess access, int chunkMiB, Action<long> progress, CancellationToken token)
    {
        using var prepared = await SendAsync(HttpMethod.Get,
            $"{YandexApi}/resources/upload?path={Uri.EscapeDataString(stage)}&overwrite=false", access, null, token);
        await RequireAsync(prepared, token);
        using var upload = Parse(await prepared.Content.ReadAsStringAsync(token));
        var href = ValidateYandexUploadLink(upload.RootElement.GetProperty("href").GetString());
        await runner.ReadFileAsync(source, async (stream, ct) =>
        {
            if (file.Length == 0) await RequireEofAsync(stream, ct);
            using var content = new ExactStreamContent(stream, file.Length, chunkMiB * 1024 * 1024, progress);
            content.Headers.ContentType = new("application/octet-stream");
            // The signed upload URL authenticates itself. Never attach the account token to it.
            using var sent = await SendAsync(HttpMethod.Put, href.AbsoluteUri, null, content, ct);
            await RequireAsync(sent, ct);
        }, token);
        if (upload.RootElement.TryGetProperty("operation_id", out var operation) && !string.IsNullOrWhiteSpace(operation.GetString()))
            await WaitYandexAsync(new Uri($"{YandexApi}/operations/{Uri.EscapeDataString(operation.GetString()!)}"), access, token);
        for (var attempt = 0; attempt < 6; attempt++)
        {
            if (await YandexMatchesAsync(stage, file, access, token, requireHash: false)) return;
            await Task.Delay(TimeSpan.FromSeconds(2), token);
        }
        throw new RcloneException(RcloneFailure.Transient);
    }

    private async Task<bool> YandexMatchesAsync(string path, PlannedFile file, CloudAccess access,
        CancellationToken token, bool requireHash = true)
    {
        using var response = await SendAsync(HttpMethod.Get,
            $"{YandexApi}/resources?path={Uri.EscapeDataString(path)}&fields=type,size,md5,sha256", access, null, token);
        if (response.StatusCode == HttpStatusCode.NotFound) return false;
        await RequireAsync(response, token);
        using var json = Parse(await response.Content.ReadAsStringAsync(token));
        var item = json.RootElement;
        if (!item.TryGetProperty("type", out var type) || type.GetString() != "file" ||
            !item.TryGetProperty("size", out var size) || size.GetInt64() != file.Length ||
            MatchingHash(file, item, ("md5", "md5"), ("sha256", "sha256")) is false ||
            requireHash && MatchingHash(file, item, ("md5", "md5"), ("sha256", "sha256")) is not true)
            throw new RcloneException(RcloneFailure.Conflict);
        return true;
    }

    private async Task MoveYandexAsync(string stage, string final, CloudAccess access, CancellationToken token)
    {
        using var response = await SendAsync(HttpMethod.Post,
            $"{YandexApi}/resources/move?from={Uri.EscapeDataString(stage)}&path={Uri.EscapeDataString(final)}&overwrite=false",
            access, null, token);
        await RequireAsync(response, token);
        if (response.StatusCode == HttpStatusCode.Accepted)
        {
            using var json = Parse(await response.Content.ReadAsStringAsync(token));
            var operation = ValidateLink(new Uri(json.RootElement.GetProperty("href").GetString()!), "cloud-api.yandex.net");
            if (!operation.AbsolutePath.StartsWith("/v1/disk/operations/", StringComparison.Ordinal))
                throw new IOException("Provider returned an invalid operation URL.");
            await WaitYandexAsync(operation, access, token);
        }
    }

    private async Task WaitYandexAsync(Uri operation, CloudAccess access, CancellationToken token)
    {
        for (var attempt = 0; attempt < 300; attempt++)
        {
            using var response = await SendAsync(HttpMethod.Get, operation.AbsoluteUri, access, null, token);
            await RequireAsync(response, token);
            using var json = Parse(await response.Content.ReadAsStringAsync(token));
            var status = json.RootElement.GetProperty("status").GetString();
            if (status == "success") return;
            if (status != "in-progress") throw new RcloneException(RcloneFailure.Conflict);
            await Task.Delay(1000, token);
        }
        throw new RcloneException(RcloneFailure.Transient);
    }

    private static bool? MatchingHash(PlannedFile file, JsonElement item, params (string Source, string Provider)[] algorithms)
    {
        if (file.SourceHashes is null) return null;
        foreach (var (source, provider) in algorithms.Reverse())
            if (file.SourceHashes.TryGetValue(source, out var expected) && item.TryGetProperty(provider, out var value) &&
                value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString()))
                return expected.Equals(value.GetString(), StringComparison.OrdinalIgnoreCase);
        return null;
    }

    private static async Task RequireEofAsync(Stream stream, CancellationToken token)
    {
        if (await stream.ReadAsync(new byte[1], token) != 0) throw new IOException("Source size changed during transfer.");
    }

    private static AuthenticationHeaderValue Bearer(CloudAccess access) => new("Bearer", access.Token);

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string uri, CloudAccess? access,
        HttpContent? content, CancellationToken token)
    {
        using var request = new HttpRequestMessage(method, uri) { Content = content };
        if (access is not null) request.Headers.Authorization = uri.StartsWith(YandexApi, StringComparison.Ordinal)
            ? new AuthenticationHeaderValue("OAuth", access.Token) : Bearer(access);
        return await SendAsync(request, token);
    }

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        try { return await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token); }
        catch (HttpRequestException) { throw new RcloneException(RcloneFailure.Transient); }
    }

    private static async Task RequireAsync(HttpResponseMessage response, CancellationToken token)
    {
        if (response.IsSuccessStatusCode) return;
        var after = response.Headers.RetryAfter?.Delta;
        if (after is null && response.Headers.RetryAfter?.Date is { } date)
            after = date > DateTimeOffset.UtcNow ? date - DateTimeOffset.UtcNow : TimeSpan.Zero;
        var code = (int)response.StatusCode;
        var message = code == 403 ? await response.Content.ReadAsStringAsync(token) : "";
        var failure = code switch
        {
            401 => RcloneFailure.Authentication,
            403 when message.Contains("quota", StringComparison.OrdinalIgnoreCase) || message.Contains("dailyLimit", StringComparison.OrdinalIgnoreCase) => RcloneFailure.Quota,
            403 when message.Contains("rateLimit", StringComparison.OrdinalIgnoreCase) => RcloneFailure.RateLimited,
            403 => RcloneFailure.Authentication,
            404 => RcloneFailure.Missing,
            409 or 412 => RcloneFailure.Conflict,
            308 => RcloneFailure.Transient,
            429 => RcloneFailure.RateLimited,
            507 => RcloneFailure.Quota,
            >= 500 => RcloneFailure.Transient,
            _ => RcloneFailure.Permanent
        };
        throw new RcloneException(failure, after);
    }

    private static JsonDocument Parse(string json)
    {
        try { return JsonDocument.Parse(json); }
        catch (JsonException) { throw new IOException("Provider returned invalid publication metadata."); }
    }

    private static Uri ValidateLink(Uri? uri, params string[] hosts)
    {
        if (uri is null || !uri.IsAbsoluteUri || uri.Scheme != "https" || !uri.IsDefaultPort ||
            uri.UserInfo.Length > 0 || !hosts.Contains(uri.Host, StringComparer.OrdinalIgnoreCase))
            throw new IOException("Provider returned an unexpected upload or operation URL.");
        return uri;
    }

    private static Uri ValidateYandexUploadLink(string? href)
    {
        if (!Uri.TryCreate(href, UriKind.Absolute, out var uri) || uri.Scheme != "https" || !uri.IsDefaultPort ||
            uri.UserInfo.Length > 0 || !(uri.Host.EndsWith(".yandex.net", StringComparison.OrdinalIgnoreCase) ||
              uri.Host.EndsWith(".yandex.ru", StringComparison.OrdinalIgnoreCase) || uri.Host.EndsWith(".yandex.com", StringComparison.OrdinalIgnoreCase)))
            throw new IOException("Provider returned an unexpected Yandex upload URL.");
        return uri;
    }

    private sealed class ExactStreamContent(Stream source, long length, int bufferSize, Action<long> report) : HttpContent
    {
        protected override bool TryComputeLength(out long computed) { computed = length; return true; }
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            SerializeToStreamAsync(stream, context, CancellationToken.None);

        protected override async Task SerializeToStreamAsync(Stream destination, TransportContext? context, CancellationToken token)
        {
            var buffer = new byte[bufferSize];
            long sent = 0;
            if (length == 0) await RequireEofAsync(source, token);
            while (sent < length)
            {
                var size = (int)Math.Min(buffer.Length, length - sent);
                await source.ReadExactlyAsync(buffer.AsMemory(0, size), token);
                if (sent + size == length) await RequireEofAsync(source, token);
                await destination.WriteAsync(buffer.AsMemory(0, size), token);
                sent += size;
                report(sent);
            }
        }
    }
}
