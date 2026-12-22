using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Security.Cryptography;
using System.Collections.Concurrent;
using DriveMover.Domain;

namespace DriveMover.Engines.Rclone;

public interface ICloudPublisher
{
    ICloudPublisher ForCopy(CloudConnection source) => this;
    Task<string> GetAccountBindingAsync(CloudConnection connection, CancellationToken token);
    Task<BoundCloudRead> BindReadAsync(CloudConnection connection, string? expectedBinding, CancellationToken token);
    Task EnsureDirectoryAsync(CloudConnection destination, RemoteLocation directory, string expectedBinding, CancellationToken token);
    async Task PrepareDirectoriesAsync(CloudConnection destination, IReadOnlyList<RemoteLocation> directories,
        string expectedBinding, int parallel, Action prepared, CancellationToken token)
    {
        foreach (var directory in directories)
        {
            await EnsureDirectoryAsync(destination, directory, expectedBinding, token);
            prepared();
        }
    }
    Task PublishAsync(CloudConnection destination, PlannedFile file, int chunkMiB,
        Action<long> progress, Action retrying, CancellationToken token, string? expectedBinding = null, string? expectedSourceBinding = null,
        bool doubleBuffered = false);
}

/// <summary>Provider create-only publication with bounded HTTP or Rclone source reads.</summary>
public sealed partial class CloudPublisher(IRcloneRunner runner, CloudConnections connections, HttpClient? transport = null,
    Func<string?>? folderCachePath = null) : ICloudPublisher
{
    public ICloudPublisher ForCopy(CloudConnection source) => new CloudPublisher(runner, connections, transport, folderCachePath) { _copy = new(source) };

    private static readonly HttpClient DefaultTransport = new(new HttpClientHandler { AllowAutoRedirect = false })
        { Timeout = Timeout.InfiniteTimeSpan };
    private HttpClient Http => transport ?? DefaultTransport;
    private const string GoogleApi = "https://www.googleapis.com/drive/v3";
    private const string GoogleUpload = "https://www.googleapis.com/upload/drive/v3/files";
    private const string YandexApi = "https://cloud-api.yandex.net/v1/disk";
    private readonly SemaphoreSlim _credentialGate = new(1, 1);

    // These characters can represent backend-specific encoded filenames. Publication must not
    // guess how to translate them into a different provider's path syntax.
    public static bool CanPublishPath(string path) =>
        !path.Any(c => c is '‛' or '\uFFFD' || c is >= '\u2400' and <= '\u2426' || c is >= '\uFF01' and <= '\uFF5E');

    public async Task PublishAsync(CloudConnection destination, PlannedFile file, int chunkMiB,
        Action<long> progress, Action retrying, CancellationToken token, string? expectedBinding = null, string? expectedSourceBinding = null,
        bool doubleBuffered = false) =>
        await PublishPreparedAsync(destination, file, chunkMiB, progress, retrying, token, expectedBinding, expectedSourceBinding, doubleBuffered, null);

    internal async Task PublishPreparedAsync(CloudConnection destination, PlannedFile file, int chunkMiB,
        Action<long> progress, Action retrying, CancellationToken token, string? expectedBinding, string? expectedSourceBinding,
        bool doubleBuffered, byte[]? prepared)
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
        var forceRefresh = false;

        for (var attempt = 0; ; attempt++)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                // Reuse only a verified snapshot of the unchanged configuration.
                var (access, binding) = await PublicationAccessAsync(destination, expectedBinding, forceRefresh, attempt > 0, token);
                expectedBinding ??= binding;
                // Verify both accounts before any destination write. Every source read uses an
                // immutable in-memory configuration derived from the exact verified access token.
                var sourceConnection = _copy?.Source is { } current && current.Name == source.Name
                    ? current : await connections.RequireAsync(source.Name, token);
                var (sourceAccess, sourceBinding) = await PublicationAccessAsync(sourceConnection, expectedSourceBinding, forceRefresh, attempt > 0, token);
                expectedSourceBinding ??= sourceBinding;
                ReadSource sourceReader = prepared is null ? Reader(sourceConnection, sourceAccess, file) :
                    async (_, consume, ct) =>
                    {
                        using var stream = new MemoryStream(prepared, writable: false);
                        await consume(stream, ct);
                    };
                forceRefresh = false;

                if (destination.Provider == "drive")
                {
                    var resolvedParent = await PublicationParentAsync(parent, access, binding, attempt > 0, token);
                    if (googleParent is not null && googleParent != resolvedParent) throw new RcloneException(RcloneFailure.Conflict);
                    googleParent = resolvedParent;
                    googleId ??= await PublicationIdAsync(access, binding, token);
                    if (attempt > 0 && await GoogleAlreadyCreatedAsync(googleId, file, name, googleParent, access, token)) { progress(file.Length); return; }
                    await UploadGoogleAsync(sourceReader, source, file, name, googleParent, googleId, access, chunkMiB, doubleBuffered, progress, token);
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
                        DriveMover.Application.TransferLimits.RecordRecovery(new RemoteLocation(target.Name, stageFolder).ToString());
                        await UploadYandexStageAsync(sourceReader, source, file, stage, access, chunkMiB, doubleBuffered, progress, token);
                        stageUploaded = true;
                    }
                    await MoveYandexAsync(stage, final, access, token);
                    DriveMover.Application.TransferLimits.ClearRecovery(new RemoteLocation(target.Name, stageFolder).ToString());
                }
                else throw new NotSupportedException("No create-only publication method for this provider.");
                return;
            }
            catch (RcloneException ex) when (attempt < 3 && ex.Failure is RcloneFailure.Transient or RcloneFailure.RateLimited or RcloneFailure.Authentication)
            {
                forceRefresh = ex.Failure == RcloneFailure.Authentication;
                var delay = ex.RetryAfter ?? TimeSpan.FromSeconds(Math.Pow(2, attempt + 1));
                DriveMover.Application.TransferLimits.RetryAt = DateTimeOffset.UtcNow + delay;
                retrying();
                await Task.Delay(delay, token);
            }
            catch (RcloneException ex) when (destination.Provider == "yandex")
            {
                throw new RcloneException(ex.Failure, ex.RetryAfter, $"Cloud staging file, if retained: {new RemoteLocation(target.Name, stageFolder)}");
            }
        }
    }

    private async Task<(CloudAccess Access, string? Fingerprint)> GetAccessAsync(CloudConnection connection, bool forceRefresh, CancellationToken token)
    {
        // Serialize token refreshes without retaining credentials between calls or migrations.
        await _credentialGate.WaitAsync(token);
        try
        {
            CloudAccess? access = null;
            try { access = await connections.AccessAsync(connection, token); }
            catch (RcloneException ex) when (ex.Failure == RcloneFailure.Authentication) { }
            if (!forceRefresh && access is not null && access.ExpiresAt > DateTimeOffset.UtcNow.AddMinutes(1))
                return (access, connections.TryConfigFingerprint());
            // Rclone owns refresh. Read the current token again after opening the backend.
            var root = new RemoteLocation(connection.Name, "").Argument;
            var refreshed = await runner.RunAsync(["about", root, "--json"], token);
            if (refreshed.Failure is RcloneFailure.Permanent or RcloneFailure.Authentication or RcloneFailure.Missing)
                refreshed = await runner.RunAsync(["lsjson", root, "--max-depth", "1"], token);
            refreshed.RequireSuccess();
            return (await connections.AccessAsync(connection, token), connections.TryConfigFingerprint());
        }
        finally { _credentialGate.Release(); }
    }

    public async Task<string> GetAccountBindingAsync(CloudConnection connection, CancellationToken token) =>
        (await BindReadAsync(connection, null, token)).AccountBinding;

    public async Task<BoundCloudRead> BindReadAsync(CloudConnection connection, string? expectedBinding, CancellationToken token)
    {
        var refresh = false;
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                var (access, binding) = await GetVerifiedAccessAsync(connection, expectedBinding, refresh, token);
                return new(binding, access.ReadSnapshot(connection));
            }
            catch (RcloneException ex) when (attempt < 3 && ex.Failure is RcloneFailure.Transient or RcloneFailure.RateLimited or RcloneFailure.Authentication)
            {
                refresh = ex.Failure == RcloneFailure.Authentication;
                await Task.Delay(ex.RetryAfter ?? TimeSpan.FromSeconds(Math.Pow(2, attempt + 1)), token);
            }
        }
    }

    private async Task<(CloudAccess Access, string Binding)> GetVerifiedAccessAsync(CloudConnection connection,
        string? expectedBinding, bool forceRefresh, CancellationToken token)
    {
        var (access, binding, _) = await GetVerifiedAccessWithFingerprintAsync(connection, expectedBinding, forceRefresh, token);
        return (access, binding);
    }

    private async Task<(CloudAccess Access, string Binding, string? Fingerprint)> GetVerifiedAccessWithFingerprintAsync(
        CloudConnection connection, string? expectedBinding, bool forceRefresh, CancellationToken token)
    {
        var (access, fingerprint) = await GetAccessAsync(connection, forceRefresh, token);
        var uri = connection.Provider switch
        {
            "drive" => $"{GoogleApi}/about?fields=user(permissionId)",
            "yandex" => $"{YandexApi}?fields=user.uid,total_space,used_space",
            _ => throw new NotSupportedException("No account identity endpoint for this provider.")
        };
        using var response = await SendAsync(HttpMethod.Get, uri, access, null, token);
        await RequireAsync(response, token);
        using var metadata = Parse(await response.Content.ReadAsStringAsync(token));
        var key = connection.Provider == "drive" ? "permissionId" : "uid";
        if (!metadata.RootElement.TryGetProperty("user", out var user) || user.ValueKind != JsonValueKind.Object ||
            !user.TryGetProperty(key, out var identity))
            throw new IOException($"Connection '{connection.Name}' account identity is unavailable. Authorize account information access and review the migration again.");
        var account = identity.ValueKind == JsonValueKind.String ? identity.GetString() :
            connection.Provider == "yandex" && identity.ValueKind == JsonValueKind.Number ? identity.GetRawText() : null;
        if (string.IsNullOrWhiteSpace(account)) throw new IOException($"Connection '{connection.Name}' account identity is unavailable. Review the migration again.");

        string? applicationRoot = null;
        if (connection.Provider == "yandex" && access.AppFolder)
        {
            // app:/ depends on the OAuth application as well as the user. An externally
            // replaced token can belong to another app even if its configured client ID and
            // the user's UID are unchanged. Bind the actual application root resource too.
            using var root = await SendAsync(HttpMethod.Get,
                $"{YandexApi}/resources?path={Uri.EscapeDataString("app:/")}&fields=type,resource_id", access, null, token);
            await RequireAsync(root, token);
            using var rootMetadata = Parse(await root.Content.ReadAsStringAsync(token));
            var item = rootMetadata.RootElement;
            if (item.TryGetProperty("type", out var kind) && kind.GetString() == "dir" &&
                item.TryGetProperty("resource_id", out var resourceId) && resourceId.ValueKind == JsonValueKind.String)
                applicationRoot = resourceId.GetString();
            if (string.IsNullOrWhiteSpace(applicationRoot))
                throw new IOException("Yandex application folder identity is unavailable. Review the connection before transferring.");
        }

        // Persist only a digest of the provider's stable account and selected namespace. Token
        // rotation for the same account is allowed; a different account or root fails closed.
        var binding = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            connection.Provider, connection.Name, connection.Scope, Account = account,
            access.RootId, access.RootFolderId, access.TeamDriveId, access.AppFolder, access.ClientId, ApplicationRoot = applicationRoot
        })));
        if (expectedBinding is not null && !binding.Equals(expectedBinding, StringComparison.Ordinal))
            throw new IOException($"Connection '{connection.Name}' account or root changed since review. Review a new migration plan.");
        if (_copy is not null && connection == _copy.Source && connection.Provider == "yandex" &&
            metadata.RootElement.TryGetProperty("total_space", out var total) && total.ValueKind == JsonValueKind.Number &&
            metadata.RootElement.TryGetProperty("used_space", out var used) && used.ValueKind == JsonValueKind.Number &&
            total.TryGetInt64(out var capacity) && capacity >= 0 && used.TryGetInt64(out var bytes) && bytes > capacity)
        {
            // Over-quota accounts can reject download links even while ordinary bound reads work.
            _copy.UseYandexPipe = true;
            DriveMover.Application.TransferLimits.SourceStorageRestricted = true;
        }
        return (access, binding, fingerprint);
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
            parent = await FindGoogleFolderAsync(parent, segment, access, token) ?? throw new RcloneException(RcloneFailure.Missing);
        }
        return parent;
    }

    private async Task<string?> FindGoogleFolderAsync(string parent, string segment, CloudAccess access, CancellationToken token)
    {
        var escaped = segment.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("'", "\\'", StringComparison.Ordinal);
        var query = $"'{parent}' in parents and name = '{escaped}' and trashed = false";
        using var response = await SendAsync(HttpMethod.Get,
            $"{GoogleApi}/files?q={Uri.EscapeDataString(query)}&fields=nextPageToken,files(id,mimeType)&pageSize=100&supportsAllDrives=true&includeItemsFromAllDrives=true",
            access, null, token);
        await RequireAsync(response, token);
        using var json = Parse(await response.Content.ReadAsStringAsync(token));
        var files = json.RootElement.GetProperty("files");
        if (json.RootElement.TryGetProperty("nextPageToken", out var next) && !string.IsNullOrEmpty(next.GetString()))
            throw new RcloneException(RcloneFailure.Conflict);
        if (files.GetArrayLength() == 0) return null;
        if (files.GetArrayLength() != 1 || files[0].GetProperty("mimeType").GetString() != "application/vnd.google-apps.folder")
            throw new RcloneException(RcloneFailure.Conflict);
        return ValidateGoogleId(files[0].GetProperty("id").GetString());
    }

    public async Task EnsureDirectoryAsync(CloudConnection destination, RemoteLocation directory, string expectedBinding, CancellationToken token)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedBinding);
        if (directory.Name != destination.Name || !CanPublishPath(directory.Folder)) throw new IOException("Invalid destination directory.");
        var reservedIds = new Dictionary<(string Parent, string Name), string>();
        var forceRefresh = false;
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                // Folder creation also uses the bound token. A config edit cannot redirect an
                // Rclone mkdir to a different account between identity verification and a write.
                var (access, _) = await GetVerifiedAccessAsync(destination, expectedBinding, forceRefresh, token);
                await EnsureDirectoryCoreAsync(destination, directory, access, reservedIds, token);
                return;
            }
            catch (RcloneException ex) when (attempt < 3 && ex.Failure is RcloneFailure.Transient or RcloneFailure.RateLimited or RcloneFailure.Authentication)
            {
                forceRefresh = ex.Failure == RcloneFailure.Authentication;
                await Task.Delay(ex.RetryAfter ?? TimeSpan.FromSeconds(Math.Pow(2, attempt + 1)), token);
            }
        }
    }

    private async Task EnsureDirectoryCoreAsync(CloudConnection destination, RemoteLocation directory, CloudAccess access,
        Dictionary<(string Parent, string Name), string> reservedIds, CancellationToken token)
    {
        if (directory.Folder.Length == 0) return;
        if (destination.Provider == "drive")
        {
            var parent = ValidateGoogleId(access.RootId);
            foreach (var name in directory.Folder.Split('/'))
            {
                var key = (parent, name);
                var existing = await FindGoogleFolderAsync(parent, name, access, token);
                if (existing is not null)
                {
                    if (reservedIds.TryGetValue(key, out var reserved) && reserved != existing) throw new RcloneException(RcloneFailure.Conflict);
                    parent = existing;
                    continue;
                }
                if (!reservedIds.TryGetValue(key, out var id))
                {
                    id = await GenerateGoogleIdAsync(access, token);
                    reservedIds.Add(key, id);
                }
                var metadata = new { id, name, parents = new[] { parent }, mimeType = "application/vnd.google-apps.folder" };
                using var created = await SendAsync(HttpMethod.Post, $"{GoogleApi}/files?supportsAllDrives=true&fields=id", access,
                    JsonContent.Create(metadata), token);
                // A retried create with the same generated ID can conflict because the earlier
                // request succeeded. Check the object before retrying, without allocating a new ID.
                if (created.StatusCode != HttpStatusCode.Conflict) await RequireAsync(created, token);
                // A same-name concurrent folder is ambiguous, even when both objects are preserved.
                parent = await FindGoogleFolderAsync(parent, name, access, token) ?? throw new RcloneException(RcloneFailure.Transient);
                if (parent != id) throw new RcloneException(RcloneFailure.Conflict);
            }
        }
        else if (destination.Provider == "yandex")
        {
            var path = access.AppFolder ? "app:/" : "disk:/";
            foreach (var name in directory.Folder.Split('/'))
            {
                path += name;
                await EnsureYandexPathAsync(path, access, token);
                path += "/";
            }
        }
    }

    private async Task EnsureYandexPathAsync(string path, CloudAccess access, CancellationToken token)
    {
        var uri = $"{YandexApi}/resources?path={Uri.EscapeDataString(path)}";
        using var created = await SendAsync(HttpMethod.Put, uri, access, null, token);
        if (created.StatusCode == HttpStatusCode.Conflict)
        {
            using var existing = await SendAsync(HttpMethod.Get, uri + "&fields=type", access, null, token);
            await RequireAsync(existing, token);
            using var json = Parse(await existing.Content.ReadAsStringAsync(token));
            if (json.RootElement.GetProperty("type").GetString() != "dir") throw new RcloneException(RcloneFailure.Conflict);
        }
        else await RequireAsync(created, token);
    }

    private static string ValidateGoogleId(string? id) =>
        !string.IsNullOrEmpty(id) && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')
            ? id : throw new IOException("Provider returned an invalid Google Drive ID.");

    public async Task PrepareDirectoriesAsync(CloudConnection destination, IReadOnlyList<RemoteLocation> directories,
        string expectedBinding, int parallel, Action prepared, CancellationToken token)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedBinding);
        if (directories.Any(directory => directory.Name != destination.Name || !CanPublishPath(directory.Folder) ||
            directory.Folder.Length > 0 && !RemoteLocation.ValidRelative(directory.Folder)))
            throw new IOException("Invalid destination directory.");
        var requested = directories.GroupBy(directory => directory.Folder, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);
        var paths = new HashSet<string>(StringComparer.Ordinal);
        foreach (var directory in requested.Keys)
        {
            var path = directory;
            while (path.Length > 0 && paths.Add(path)) path = Parent(path);
        }
        using var metadata = new FolderMetadataCache(destination.Provider == "drive" ? folderCachePath?.Invoke() : null);
        var (access, _) = await GetVerifiedAccessAsync(destination, expectedBinding, false, token);
        var resolved = new ConcurrentDictionary<string, string>(StringComparer.Ordinal);
        if (destination.Provider == "drive") resolved[""] = ValidateGoogleId(access.RootId);
        var options = new ParallelOptions { MaxDegreeOfParallelism = Math.Clamp(parallel, 1, 16), CancellationToken = token };
        void Completed(string path)
        {
            if (requested.TryGetValue(path, out var count))
                for (var index = 0; index < count; index++) prepared();
        }
        Completed("");
        foreach (var level in paths.GroupBy(path => path.Count(character => character == '/')).OrderBy(group => group.Key))
        {
            token.ThrowIfCancellationRequested();
            if (access.ExpiresAt <= DateTimeOffset.UtcNow.AddMinutes(1))
                (access, _) = await GetVerifiedAccessAsync(destination, expectedBinding, false, token);
            if (destination.Provider == "drive")
            {
                // Each parent is resolved once in this attempt. List siblings together to avoid
                // repeating the ancestor walk or issuing one query per sibling folder.
                var existing = new ConcurrentDictionary<string, string>(StringComparer.Ordinal);
                await Parallel.ForEachAsync(level.GroupBy(Parent), options, async (siblings, ct) =>
                {
                    var parent = resolved[siblings.Key];
                    var names = siblings.Select(Name).ToArray();
                    var found = await RetryDirectoryAsync(destination, expectedBinding, access,
                        (verified, cancellation) => FindGoogleChildrenAsync(parent, names, verified, cancellation), ct);
                    foreach (var path in siblings)
                        if (found.TryGetValue(Name(path), out var id)) existing[path] = id;
                });
                await Parallel.ForEachAsync(level, options, async (path, ct) =>
                {
                    var parent = resolved[Parent(path)];
                    var name = Name(path);
                    var key = FolderMetadataCache.Key(expectedBinding, parent, name);
                    var remembered = metadata.Get(key);
                    if (!existing.TryGetValue(path, out var id))
                    {
                        // A remembered reservation is only reused after a fresh name lookup.
                        // Confirm the created object under its expected parent before reuse.
                        string? reserved = remembered is { Pending: true } ? remembered.Id : null;
                        id = await RetryDirectoryAsync(destination, expectedBinding, access, async (verified, cancellation) =>
                        {
                            // Before creating any missing child, re-resolve the live parent path.
                            // Cached IDs from earlier levels may have been moved by another client.
                            if (Parent(path).Length > 0 && await GoogleParentAsync(Parent(path), verified, cancellation) != parent)
                                throw new RcloneException(RcloneFailure.Conflict);
                            reserved ??= await GenerateGoogleIdAsync(verified, cancellation);
                            metadata.Remember(key, reserved, pending: true);
                            var body = new { id = reserved, name, parents = new[] { parent }, mimeType = "application/vnd.google-apps.folder" };
                            using var created = await SendAsync(HttpMethod.Post, $"{GoogleApi}/files?supportsAllDrives=true&fields=id",
                                verified, JsonContent.Create(body), cancellation);
                            if (created.StatusCode != HttpStatusCode.Conflict) await RequireAsync(created, cancellation);
                            var actual = await FindGoogleFolderAsync(parent, name, verified, cancellation) ?? throw new RcloneException(RcloneFailure.Transient);
                            if (actual != reserved) throw new RcloneException(RcloneFailure.Conflict);
                            return actual;
                        }, ct);
                    }
                    metadata.Remember(key, id, pending: false);
                    resolved[path] = id;
                    if (_copy is not null)
                        _copy.Folders[(expectedBinding, path)] = (id, System.Diagnostics.Stopwatch.GetTimestamp());
                    Completed(path);
                });
            }
            else if (destination.Provider == "yandex")
            {
                await Parallel.ForEachAsync(level, options, async (path, ct) =>
                {
                    await RetryDirectoryAsync(destination, expectedBinding, access, async (verified, cancellation) =>
                    {
                        await EnsureYandexPathAsync((verified.AppFolder ? "app:/" : "disk:/") + path, verified, cancellation);
                        return true;
                    }, ct);
                    Completed(path);
                });
            }
            else throw new NotSupportedException("No folder preparation method for this provider.");
            metadata.Flush();
        }
    }

    private static string Parent(string path) => path.Contains('/') ? path[..path.LastIndexOf('/')] : "";
    private static string Name(string path) => path[(path.LastIndexOf('/') + 1)..];

    private async Task<T> RetryDirectoryAsync<T>(CloudConnection destination, string expectedBinding, CloudAccess access,
        Func<CloudAccess, CancellationToken, Task<T>> operation, CancellationToken token)
    {
        var refresh = false;
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                if (refresh || access.ExpiresAt <= DateTimeOffset.UtcNow.AddMinutes(1))
                    (access, _) = await GetVerifiedAccessAsync(destination, expectedBinding, refresh, token);
                return await operation(access, token);
            }
            catch (RcloneException ex) when (attempt < 3 && ex.Failure is RcloneFailure.Transient or RcloneFailure.RateLimited or RcloneFailure.Authentication)
            {
                refresh = ex.Failure == RcloneFailure.Authentication;
                await Task.Delay(ex.RetryAfter ?? TimeSpan.FromSeconds(Math.Pow(2, attempt + 1)), token);
            }
        }
    }

    private async Task<Dictionary<string, string>> FindGoogleChildrenAsync(string parent, IReadOnlyList<string> names,
        CloudAccess access, CancellationToken token)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (names.Count == 1)
        {
            if (await FindGoogleFolderAsync(parent, names[0], access, token) is { } id) result.Add(names[0], id);
            return result;
        }
        var requested = names.ToHashSet(StringComparer.Ordinal);
        var query = $"'{parent}' in parents and trashed = false";
        string? page = null;
        do
        {
            var uri = $"{GoogleApi}/files?q={Uri.EscapeDataString(query)}&fields=nextPageToken,incompleteSearch,files(id,name,mimeType)&pageSize=1000&supportsAllDrives=true&includeItemsFromAllDrives=true";
            if (page is not null) uri += "&pageToken=" + Uri.EscapeDataString(page);
            using var response = await SendAsync(HttpMethod.Get, uri, access, null, token);
            await RequireAsync(response, token);
            using var json = Parse(await response.Content.ReadAsStringAsync(token));
            if (json.RootElement.TryGetProperty("incompleteSearch", out var incomplete) && incomplete.GetBoolean())
                throw new RcloneException(RcloneFailure.Transient);
            foreach (var file in json.RootElement.GetProperty("files").EnumerateArray())
            {
                var name = file.GetProperty("name").GetString();
                if (name is null || !requested.Contains(name)) continue;
                if (file.GetProperty("mimeType").GetString() != "application/vnd.google-apps.folder" ||
                    !result.TryAdd(name, ValidateGoogleId(file.GetProperty("id").GetString())))
                    throw new RcloneException(RcloneFailure.Conflict);
            }
            page = json.RootElement.TryGetProperty("nextPageToken", out var next) ? next.GetString() : null;
        } while (!string.IsNullOrEmpty(page));
        return result;
    }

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

    private async Task UploadGoogleAsync(ReadSource sourceReader, RemoteLocation source, PlannedFile file, string name, string parent, string id,
        CloudAccess access, int chunkMiB, bool doubleBuffered, Action<long> progress, CancellationToken token)
    {
        var metadata = new { id, name, parents = new[] { parent }, mimeType = "application/octet-stream", modifiedTime = file.ModifiedUtc };
        if (file.Length == 0)
        {
            await sourceReader(source, async (stream, ct) => await RequireEofAsync(stream, ct), token);
            using var empty = await SendAsync(HttpMethod.Post, $"{GoogleApi}/files?supportsAllDrives=true&fields=id", access,
                JsonContent.Create(metadata), token);
            await RequireAsync(empty, token);
            return;
        }

        // Small files need one create request, with the same reserved ID and retry checks.
        if (_copy is not null && file.Length <= Math.Min(4, chunkMiB) * 1048576L)
        {
            await sourceReader(source, async (stream, ct) =>
            {
                var bytes = new byte[(int)file.Length];
                await stream.ReadExactlyAsync(bytes, ct);
                await RequireEofAsync(stream, ct);
                using var parts = new MultipartContent("related");
                parts.Add(new StringContent(JsonSerializer.Serialize(metadata), System.Text.Encoding.UTF8, "application/json"));
                var payload = new TrackedChunkContent(bytes);
                payload.Headers.ContentType = new("application/octet-stream");
                parts.Add(payload);
                using var created = await SendAsync(HttpMethod.Post,
                    $"{GoogleUpload}?uploadType=multipart&supportsAllDrives=true&fields=id", access, parts, ct);
                await RequireAsync(created, ct);
                progress(file.Length);
            }, token);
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

        using var sourceCancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
        await sourceReader(source, async (stream, _) =>
        {
            await TransferChunksAsync(stream, file.Length, chunkMiB * 1024 * 1024, doubleBuffered, sourceCancellation, async (buffer, offset, ct) =>
            {
                using var content = new TrackedChunkContent(buffer);
                content.Headers.ContentType = new("application/octet-stream");
                content.Headers.ContentRange = new ContentRangeHeaderValue(offset, offset + buffer.Length - 1, file.Length);
                using var uploaded = await SendAsync(HttpMethod.Put, session.AbsoluteUri, access, content, ct);
                offset += buffer.Length;
                if (offset == file.Length) await RequireAsync(uploaded, ct);
                else
                {
                    // A 308 is the expected resumable acknowledgment, not an HTTP error.
                    // Every other unsuccessful response must retain its provider failure class.
                    if ((int)uploaded.StatusCode != 308) await RequireAsync(uploaded, ct);
                    if ((int)uploaded.StatusCode != 308 || !uploaded.Headers.TryGetValues("Range", out var range) ||
                        range.SingleOrDefault() != $"bytes=0-{offset - 1}")
                        throw new RcloneException(RcloneFailure.Transient);
                }
                progress(offset);
            }, token);
        }, sourceCancellation.Token);
    }

    private async Task UploadYandexStageAsync(ReadSource sourceReader, RemoteLocation source, PlannedFile file, string stage,
        CloudAccess access, int chunkMiB, bool doubleBuffered, Action<long> progress, CancellationToken token)
    {
        using var prepared = await SendAsync(HttpMethod.Get,
            $"{YandexApi}/resources/upload?path={Uri.EscapeDataString(stage)}&overwrite=false", access, null, token);
        await RequireAsync(prepared, token);
        using var upload = Parse(await prepared.Content.ReadAsStringAsync(token));
        var href = ValidateYandexLink(upload.RootElement.GetProperty("href").GetString());
        using var sourceCancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
        await sourceReader(source, async (stream, ct) =>
        {
            if (file.Length == 0) await RequireEofAsync(stream, ct);
            using var content = new ExactStreamContent(stream, file.Length, chunkMiB * 1024 * 1024, doubleBuffered, sourceCancellation, progress);
            content.Headers.ContentType = new("application/octet-stream");
            // The signed upload URL authenticates itself. Never attach the account token to it.
            using var sent = await SendAsync(HttpMethod.Put, href.AbsoluteUri, null, content, token);
            await RequireAsync(sent, token);
        }, sourceCancellation.Token);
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
        await DriveMover.Application.TransferLimits.ApiAsync(token);
        try
        {
            var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
            if (response.IsSuccessStatusCode) DriveMover.Application.TransferLimits.ApiSucceeded();
            return response;
        }
        catch (HttpRequestException ex)
        {
            // HttpClient can wrap a premature source EOF while serializing a streaming upload.
            // Preserve that signal so the Rclone reader can inspect its actual child exit status.
            for (Exception? cause = ex.InnerException; cause is not null; cause = cause.InnerException)
                if (cause is PrematureSourceEndException) throw new EndOfStreamException("Source stream ended before the reviewed size.");
            throw new RcloneException(RcloneFailure.Transient);
        }
    }

    // At most two payload arrays exist for one file. The next read owns its buffer
    // until complete; the current upload owns the other until the provider acknowledges it.
    private static async Task TransferChunksAsync(Stream source, long length, int chunkSize, bool doubleBuffered,
        CancellationTokenSource sourceCancellation, Func<ReadOnlyMemory<byte>, long, CancellationToken, Task> send,
        CancellationToken token)
    {
        if (length == 0) return;
        var current = new byte[(int)Math.Min(length, chunkSize)];
        byte[]? spare = doubleBuffered && length > current.Length
            ? new byte[(int)Math.Min(length - current.Length, chunkSize)] : null;
        async Task FillAsync(byte[] buffer, long offset)
        {
            var size = (int)Math.Min(buffer.Length, length - offset);
            await source.ReadExactlyAsync(buffer.AsMemory(0, size), sourceCancellation.Token);
            if (offset + size == length) await RequireEofAsync(source, sourceCancellation.Token);
        }

        long offset = 0;
        await FillAsync(current, offset);
        while (offset < length)
        {
            var size = (int)Math.Min(current.Length, length - offset);
            var nextOffset = offset + size;
            var readAhead = spare is not null && nextOffset < length ? FillAsync(spare, nextOffset) : null;
            try { await send(current.AsMemory(0, size), offset, token); }
            catch
            {
                // Abort an outstanding pipe read before unwinding or retrying. Keep the
                // destination error (quota, conflict, cancellation, etc.) as the primary error.
                if (readAhead is not null)
                {
                    if (!readAhead.IsCompleted)
                    {
                        try { await sourceCancellation.CancelAsync(); }
                        catch (AggregateException) { }
                    }
                    try { await readAhead; }
                    catch (Exception) { /* The original upload failure takes precedence. */ }
                }
                throw;
            }
            offset = nextOffset;
            if (offset == length) break;
            if (readAhead is not null)
            {
                await readAhead;
                (current, spare) = (spare!, current);
            }
            else await FillAsync(current, offset);
        }
    }

    // Record bytes as the HTTP connection accepts them, rather than crediting a
    // whole resumable chunk at once. The same slices honor the configured bandwidth cap.
    private static async Task WriteTrackedAsync(Stream destination, ReadOnlyMemory<byte> buffer, CancellationToken token)
    {
        const int sliceSize = 1024 * 1024;
        for (var offset = 0; offset < buffer.Length; offset += sliceSize)
        {
            var size = Math.Min(sliceSize, buffer.Length - offset);
            await DriveMover.Application.TransferLimits.BandwidthAsync(size, token);
            await destination.WriteAsync(buffer.Slice(offset, size), token);
            DriveMover.Application.TransferLimits.RecordSent(size);
        }
    }

    private sealed class TrackedChunkContent(ReadOnlyMemory<byte> buffer) : HttpContent
    {
        protected override bool TryComputeLength(out long length) { length = buffer.Length; return true; }
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            SerializeToStreamAsync(stream, context, CancellationToken.None);
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken) =>
            WriteTrackedAsync(stream, buffer, cancellationToken);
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
            403 when message.Contains("DiskAPIDisabledForOverdraftUserError", StringComparison.Ordinal) => RcloneFailure.Overdraft,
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
        if (failure == RcloneFailure.RateLimited || code == 503 && after is not null)
            DriveMover.Application.TransferLimits.RateLimited(after);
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

    private static Uri ValidateYandexLink(string? href)
    {
        if (!Uri.TryCreate(href, UriKind.Absolute, out var uri) || uri.Scheme != "https" || !uri.IsDefaultPort ||
            uri.UserInfo.Length > 0 || !(uri.Host.EndsWith(".yandex.net", StringComparison.OrdinalIgnoreCase) ||
              uri.Host.EndsWith(".yandex.ru", StringComparison.OrdinalIgnoreCase) || uri.Host.EndsWith(".yandex.com", StringComparison.OrdinalIgnoreCase)))
            throw new IOException("Provider returned an unexpected Yandex URL.");
        return uri;
    }

    private sealed class PrematureSourceEndException() : EndOfStreamException("Source stream ended before the reviewed size.");

    private sealed class ExactStreamContent(Stream source, long length, int bufferSize, bool doubleBuffered,
        CancellationTokenSource sourceCancellation, Action<long> report) : HttpContent
    {
        protected override bool TryComputeLength(out long computed) { computed = length; return true; }
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            SerializeToStreamAsync(stream, context, CancellationToken.None);

        protected override async Task SerializeToStreamAsync(Stream destination, TransportContext? context, CancellationToken token)
        {
            using var registration = token.Register(() => sourceCancellation.Cancel());
            try
            {
                await TransferChunksAsync(source, length, bufferSize, doubleBuffered, sourceCancellation, async (buffer, offset, ct) =>
                {
                    await WriteTrackedAsync(destination, buffer, ct);
                    report(offset + buffer.Length);
                }, token);
            }
            catch (EndOfStreamException) { throw new PrematureSourceEndException(); }
        }
    }
}
