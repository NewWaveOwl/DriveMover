using System.Diagnostics;
using DriveMover.Domain;

namespace DriveMover.Engines.Rclone;

public sealed partial class CloudPublisher
{
    private delegate Task ReadSource(RemoteLocation source, Func<Stream, CancellationToken, Task> consume, CancellationToken token);

    // One instance per execution, never shared with review, verification or a resumed job.
    private CopyState? _copy;
    private sealed class CopyState(CloudConnection source)
    {
        public CloudConnection Source { get; } = source;
        public volatile bool UseYandexPipe;
        public readonly SemaphoreSlim Credentials = new(1);
        public readonly SemaphoreSlim[] Parents = Enumerable.Range(0, 32).Select(_ => new SemaphoreSlim(1)).ToArray();
        public readonly SemaphoreSlim Ids = new(1);
        public readonly Dictionary<CloudConnection, Verified> Accounts = [];
        public readonly HashSet<CloudConnection> NeedsRefresh = [];
        public readonly System.Collections.Concurrent.ConcurrentDictionary<(string Binding, string Folder), (string Id, long At)> Folders = [];
        public readonly Dictionary<string, Queue<string>> Reserved = [];
    }

    private sealed record Verified(CloudAccess Access, string Binding, string Fingerprint, long At);

    private async Task<(CloudAccess Access, string Binding)> PublicationAccessAsync(CloudConnection connection,
        string? expected, bool refresh, bool retry, CancellationToken token)
    {
        if (_copy is null || expected is null)
            return await GetVerifiedAccessAsync(connection, expected, refresh, token);

        await _copy.Credentials.WaitAsync(token);
        try
        {
            var mustRefresh = refresh || _copy.NeedsRefresh.Remove(connection);
            var fingerprint = connections.ConfigFingerprint();
            if (!retry && !mustRefresh && _copy.Accounts.TryGetValue(connection, out var cached) &&
                cached.Fingerprint == fingerprint && cached.Binding == expected &&
                cached.Access.ExpiresAt > DateTimeOffset.UtcNow.AddMinutes(1) &&
                Stopwatch.GetElapsedTime(cached.At) < TimeSpan.FromSeconds(30))
                return (cached.Access, cached.Binding);

            _copy.Accounts.Remove(connection);
            var verified = await GetVerifiedAccessWithFingerprintAsync(connection, expected, mustRefresh, token);
            if (verified.Fingerprint is not null && connections.ConfigFingerprint() == verified.Fingerprint)
                _copy.Accounts[connection] = new(verified.Access, verified.Binding, verified.Fingerprint, Stopwatch.GetTimestamp());
            return (verified.Access, verified.Binding);
        }
        finally { _copy.Credentials.Release(); }
    }

    private async Task<string> PublicationParentAsync(string folder, CloudAccess access, string binding, bool retry, CancellationToken token)
    {
        if (_copy is null) return await GoogleParentAsync(folder, access, token);
        var gate = _copy.Parents[(uint)folder.GetHashCode(StringComparison.Ordinal) % _copy.Parents.Length];
        await gate.WaitAsync(token);
        try
        {
            var key = (binding, folder);
            if (!retry && _copy.Folders.TryGetValue(key, out var cached) &&
                Stopwatch.GetElapsedTime(cached.At) < TimeSpan.FromSeconds(15)) return cached.Id;
            _copy.Folders.TryRemove(key, out _);
            var id = await GoogleParentAsync(folder, access, token);
            _copy.Folders[key] = (id, Stopwatch.GetTimestamp());
            return id;
        }
        finally { gate.Release(); }
    }

    private async Task<string> PublicationIdAsync(CloudAccess access, string binding, CancellationToken token)
    {
        if (_copy is null) return await GenerateGoogleIdAsync(access, token);
        await _copy.Ids.WaitAsync(token);
        try
        {
            if (!_copy.Reserved.TryGetValue(binding, out var ids) || ids.Count == 0)
            {
                using var response = await SendAsync(HttpMethod.Get,
                    $"{GoogleApi}/files/generateIds?count=32&space=drive&type=files", access, null, token);
                await RequireAsync(response, token);
                using var json = Parse(await response.Content.ReadAsStringAsync(token));
                var batch = json.RootElement.GetProperty("ids").EnumerateArray()
                    .Select(item => ValidateGoogleId(item.GetString())).ToArray();
                if (batch.Length is < 1 or > 32 || batch.Distinct().Count() != batch.Length)
                    throw new IOException("Invalid Google ID batch.");
                _copy.Reserved[binding] = ids = new(batch);
            }
            return ids.Dequeue();
        }
        finally { _copy.Ids.Release(); }
    }

    private ReadSource Reader(CloudConnection source, CloudAccess access, PlannedFile file)
    {
        if (_copy is not null && file.Length is > 0 and <= 8 * 1024 * 1024 &&
            CanPublishPath(RemoteLocation.Parse(file.SourcePath).Folder) &&
            (source.Provider == "yandex" && !_copy.UseYandexPipe ||
             source.Provider == "drive" && file.SourceObjectId is not null))
            return (location, consume, ct) => ReadSmallAsync(location, source, access, file, consume, ct);
        return runner.WithSnapshot(access.ReadSnapshot(source)).ReadFileAsync;
    }

    internal async Task<byte[]?> PrefetchAsync(PlannedFile file, string binding, CancellationToken token)
    {
        if (_copy is null) return null;
        var source = _copy.Source;
        var location = RemoteLocation.Parse(file.SourcePath);
        if (location.Name != source.Name) throw new IOException("Unexpected source connection.");
        try
        {
            var (access, _) = await PublicationAccessAsync(source, binding, false, false, token);
            var bytes = new byte[checked((int)file.Length)];
            await Reader(source, access, file)(location, async (stream, ct) =>
            {
                await stream.ReadExactlyAsync(bytes, ct);
                await RequireEofAsync(stream, ct);
            }, token);
            if (file.SourceHashes is { } hashes)
            {
                foreach (var (key, expected) in hashes)
                {
                    if (string.IsNullOrWhiteSpace(expected)) continue;
                    var digest = key.ToLowerInvariant() switch
                    {
                        "sha256" => System.Security.Cryptography.SHA256.HashData(bytes),
                        "md5" => System.Security.Cryptography.MD5.HashData(bytes),
                        _ => null
                    };
                    if (digest is not null && !Convert.ToHexString(digest).Equals(expected, StringComparison.OrdinalIgnoreCase))
                        throw new IOException("Source checksum changed before publication.");
                }
            }
            return bytes;
        }
        catch (RcloneException ex) when (ex.Failure is RcloneFailure.Authentication or RcloneFailure.Transient or RcloneFailure.RateLimited)
        {
            if (ex.Failure == RcloneFailure.Authentication)
            {
                await _copy.Credentials.WaitAsync(token);
                try
                {
                    _copy.Accounts.Remove(source);
                    _copy.NeedsRefresh.Add(source);
                }
                finally { _copy.Credentials.Release(); }
            }
            // Return to the normal publication retry path, which refreshes and checks both bindings.
            return null;
        }
    }

    private async Task ReadSmallAsync(RemoteLocation location, CloudConnection source, CloudAccess access,
        PlannedFile file, Func<Stream, CancellationToken, Task> consume, CancellationToken token)
    {
        string url;
        CloudAccess? authorization;
        if (source.Provider == "yandex")
        {
            var path = (access.AppFolder ? "app:/" : "disk:/") + location.Folder;
            using var metadata = await SendAsync(HttpMethod.Get,
                $"{YandexApi}/resources/download?path={Uri.EscapeDataString(path)}", access, null, token);
            try { await RequireAsync(metadata, token); }
            catch (RcloneException ex) when (metadata.StatusCode == System.Net.HttpStatusCode.Forbidden &&
                (ex.Failure is RcloneFailure.Authentication or RcloneFailure.Overdraft) && _copy is not null)
            {
                // Some Yandex accounts allow the bound Rclone reader but reject the REST link.
                // No content has been consumed or published. Keep the same token and namespace.
                if (ex.Failure == RcloneFailure.Overdraft) DriveMover.Application.TransferLimits.SourceStorageRestricted = true;
                _copy.UseYandexPipe = true;
                metadata.Dispose();
                await runner.WithSnapshot(access.ReadSnapshot(source)).ReadFileAsync(location, consume, token);
                return;
            }
            using var document = Parse(await metadata.Content.ReadAsStringAsync(token));
            url = ValidateYandexLink(document.RootElement.GetProperty("href").GetString()).AbsoluteUri;
            authorization = null;
        }
        else
        {
            url = $"{GoogleApi}/files/{ValidateGoogleId(file.SourceObjectId)}?alt=media&supportsAllDrives=true";
            authorization = access;
        }

        using var response = await SendAsync(HttpMethod.Get, url, authorization, null, token);
        await RequireAsync(response, token);
        if (response.Content.Headers.ContentLength is long length && length != file.Length)
            throw new IOException("Source size changed during transfer.");
        await using var stream = await response.Content.ReadAsStreamAsync(token);
        await consume(stream, token);
    }
}
