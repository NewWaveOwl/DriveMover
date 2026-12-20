using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DriveMover.Domain;
using DriveMover.Engines.Rclone;

namespace DriveMover.Tests;

public sealed class CloudPublicationTests : IDisposable
{
    private readonly string _root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "DriveMover.Tests", Guid.NewGuid().ToString("N"))).FullName;
    private static readonly byte[] Payload = Encoding.UTF8.GetBytes("synthetic-content");
    private static readonly string Hash = Convert.ToHexString(MD5.HashData(Payload)).ToLowerInvariant();

    private CloudPublisher Publisher(HttpMessageHandler handler, SyntheticReader reader)
    {
        var config = Path.Combine(_root, "synthetic.conf");
        File.WriteAllText(config, "");
        return new(reader, new CloudConnections(reader, config), new HttpClient(handler));
    }

    private static PlannedFile Planned(string provider) => new("file.txt", "rclone://source/file.txt",
        $"rclone://{provider}/target/file.txt", Payload.Length, DateTime.UtcNow, FileDisposition.Copy,
        SourceHashes: new Dictionary<string, string> { ["md5"] = Hash });

    [Fact]
    public async Task GoogleCreateOnlyUploadCannotUpdateConcurrentExistingObjectAndUsesGeneratedId()
    {
        var reader = new SyntheticReader();
        var existing = "concurrent-owner-content";
        var created = new Dictionary<string, string> { ["other-id"] = existing };
        var handler = new Handler(async (request, token) =>
        {
            Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
            var uri = request.RequestUri!;
            if (uri.AbsolutePath == "/drive/v3/files" && request.Method == HttpMethod.Get)
                return Folder();
            if (uri.AbsolutePath.EndsWith("/generateIds"))
            {
                Assert.Equal(HttpMethod.Get, request.Method);
                return Json("""{"ids":["new-id"]}""");
            }
            if (uri.AbsolutePath == "/upload/drive/v3/files" && request.Method == HttpMethod.Post)
            {
                using var metadata = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
                Assert.Equal("new-id", metadata.RootElement.GetProperty("id").GetString());
                Assert.Equal("file.txt", metadata.RootElement.GetProperty("name").GetString());
                Assert.Equal("folder-id", metadata.RootElement.GetProperty("parents")[0].GetString());
                Assert.Contains("uploadType=resumable", uri.Query);
                var response = new HttpResponseMessage(HttpStatusCode.OK);
                response.Headers.Location = new Uri("https://www.googleapis.com/upload/drive/v3/files?upload_id=synthetic");
                return response;
            }
            Assert.Equal(HttpMethod.Put, request.Method);
            Assert.Contains("upload_id=synthetic", uri.Query);
            Assert.Equal(new ContentRangeHeaderValue(0, Payload.Length - 1, Payload.Length), request.Content!.Headers.ContentRange);
            created.Add("new-id", Encoding.UTF8.GetString(await request.Content.ReadAsByteArrayAsync(token)));
            return Json("""{"id":"new-id"}""");
        });
        var publisher = Publisher(handler, reader);
        await publisher.PublishAsync(new("google", "drive", "drive"), Planned("google"), 1, _ => { }, () => { }, CancellationToken.None);
        Assert.Equal(existing, created["other-id"]);
        Assert.Equal(Encoding.UTF8.GetString(Payload), created["new-id"]);
        Assert.Equal(1, reader.ReadCount);
        Assert.All(handler.Requests, request => Assert.DoesNotContain("/files/other-id", request));
    }

    [Fact]
    public async Task GoogleLostFinalResponseVerifiesGeneratedIdWithoutCreatingDuplicate()
    {
        var reader = new SyntheticReader();
        var generated = 0;
        var uploads = 0;
        var handler = new Handler(async (request, token) =>
        {
            var uri = request.RequestUri!;
            if (uri.AbsolutePath == "/drive/v3/files" && request.Method == HttpMethod.Get)
                return Folder();
            if (uri.AbsolutePath.EndsWith("/generateIds"))
            { generated++; return Json("""{"ids":["new-id"]}"""); }
            if (request.Method == HttpMethod.Post)
            {
                var response = new HttpResponseMessage(HttpStatusCode.OK);
                response.Headers.Location = new Uri("https://www.googleapis.com/upload/drive/v3/files?upload_id=synthetic");
                return response;
            }
            if (request.Method == HttpMethod.Put)
            {
                uploads++;
                Assert.Equal(Payload, await request.Content!.ReadAsByteArrayAsync(token));
                var unavailable = new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
                unavailable.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.Zero);
                return unavailable;
            }
            Assert.Equal("/drive/v3/files/new-id", uri.AbsolutePath);
            return Json(JsonSerializer.Serialize(new { id = "new-id", name = "file.txt", parents = new[] { "folder-id" }, size = Payload.Length.ToString(), md5Checksum = Hash, trashed = false }));
        });
        await Publisher(handler, reader).PublishAsync(new("google", "drive", "drive"), Planned("google"), 1,
            _ => { }, () => { }, CancellationToken.None);
        Assert.Equal(1, generated);
        Assert.Equal(1, uploads);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task YandexConditionalPublicationPreservesConcurrentFileAndRetainsCloudStage(bool concurrentFile)
    {
        var reader = new SyntheticReader();
        var existing = "existing-content";
        var cloud = new Dictionary<string, string>();
        string? stage = null;
        const string final = "disk:/target/file.txt";
        var handler = new Handler(async (request, token) =>
        {
            var uri = request.RequestUri!;
            var query = ParseQuery(uri);
            if (uri.Host == "uploader.dst.yandex.net")
            {
                Assert.Null(request.Headers.Authorization);
                Assert.Equal(HttpMethod.Put, request.Method);
                cloud.Add(stage!, Encoding.UTF8.GetString(await request.Content!.ReadAsByteArrayAsync(token)));
                return new HttpResponseMessage(HttpStatusCode.Created);
            }
            Assert.Equal("OAuth", request.Headers.Authorization?.Scheme);
            if (uri.AbsolutePath.EndsWith("/upload"))
            {
                Assert.Equal("false", query["overwrite"]);
                stage = query["path"];
                Assert.StartsWith("disk:/target/.drivemover-", stage);
                Assert.NotEqual(final, stage);
                return Json("""{"href":"https://uploader.dst.yandex.net/upload-target/synthetic"}""");
            }
            if (uri.AbsolutePath.EndsWith("/move"))
            {
                Assert.Equal(HttpMethod.Post, request.Method);
                Assert.Equal("false", query["overwrite"]);
                Assert.Equal(stage, query["from"]);
                Assert.Equal(final, query["path"]);
                if (concurrentFile)
                {
                    // Another client creates the exact destination after the reviewed plan.
                    cloud.Add(final, existing);
                    return new HttpResponseMessage(HttpStatusCode.Conflict);
                }
                cloud.Add(final, cloud[stage!]);
                cloud.Remove(stage!);
                return new HttpResponseMessage(HttpStatusCode.Created);
            }
            Assert.Equal(stage, query["path"]);
            return Json(JsonSerializer.Serialize(new { type = "file", size = Payload.Length, md5 = Hash }));
        });
        Task Transfer() => Publisher(handler, reader).PublishAsync(new("yandex", "yandex", ""), Planned("yandex"), 1, _ => { }, () => { }, CancellationToken.None);
        if (concurrentFile)
        {
            var ex = await Assert.ThrowsAsync<RcloneException>(Transfer);
            Assert.Equal(RcloneFailure.Conflict, ex.Failure);
            Assert.Equal(existing, cloud[final]);
            Assert.Equal(Encoding.UTF8.GetString(Payload), cloud[stage!]);
            Assert.Contains("Cloud staging file", ex.Message);
        }
        else
        {
            await Transfer();
            Assert.Equal(Encoding.UTF8.GetString(Payload), cloud[final]);
            Assert.False(cloud.ContainsKey(stage!));
        }
    }

    [Fact]
    public async Task PublicationRejectsUnexpectedUploadUrlWithoutSendingSourceOrToken()
    {
        var reader = new SyntheticReader();
        var handler = new Handler((_, _) => Task.FromResult(Json("""{"href":"http://127.0.0.1/upload"}""")));
        await Assert.ThrowsAsync<IOException>(() => Publisher(handler, reader).PublishAsync(
            new("yandex", "yandex", ""), Planned("yandex"), 1, _ => { }, () => { }, CancellationToken.None));
        Assert.Equal(0, reader.ReadCount);
        Assert.Equal(2, handler.Requests.Count);
    }

    [Fact]
    public async Task GoogleResumablePublicationStreamsBoundedChunksAndRequiresAcknowledgment()
    {
        var bytes = Enumerable.Repeat((byte)17, 1024 * 1024 + 15).ToArray();
        var reader = new SyntheticReader(bytes);
        var uploaded = 0;
        var handler = new Handler(async (request, token) =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/generateIds"))
                return Json("""{"ids":["new-id"]}""");
            if (request.RequestUri.AbsolutePath == "/drive/v3/files" && request.Method == HttpMethod.Get)
                return Folder();
            if (request.Method == HttpMethod.Post)
            {
                var initialized = new HttpResponseMessage(HttpStatusCode.OK);
                initialized.Headers.Location = new Uri("https://www.googleapis.com/upload/drive/v3/files?upload_id=synthetic");
                return initialized;
            }
            var chunk = await request.Content!.ReadAsByteArrayAsync(token);
            Assert.InRange(chunk.Length, 1, 1024 * 1024);
            Assert.Equal(new ContentRangeHeaderValue(uploaded, uploaded + chunk.Length - 1, bytes.Length), request.Content.Headers.ContentRange);
            uploaded += chunk.Length;
            if (uploaded == bytes.Length) return Json("""{"id":"new-id"}""");
            var incomplete = new HttpResponseMessage((HttpStatusCode)308);
            Assert.True(incomplete.Headers.TryAddWithoutValidation("Range", $"bytes=0-{uploaded - 1}"));
            return incomplete;
        });
        await Publisher(handler, reader).PublishAsync(new("google", "drive", "drive"), Planned("google") with { Length = bytes.Length }, 1,
            _ => { }, () => { }, CancellationToken.None);
        Assert.Equal(bytes.Length, uploaded);
    }

    private static Dictionary<string, string> ParseQuery(Uri uri) => uri.Query.TrimStart('?')
        .Split('&', StringSplitOptions.RemoveEmptyEntries)
        .Select(item => item.Split('=', 2)).ToDictionary(item => Uri.UnescapeDataString(item[0]), item => Uri.UnescapeDataString(item[1]));

    private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK)
        { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static HttpResponseMessage Folder() => Json("""{"files":[{"id":"folder-id","mimeType":"application/vnd.google-apps.folder"}]}""");

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send,
        Func<string, string?>? accountIdentity = null) : HttpMessageHandler
    {
        public List<string> Requests { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add($"{request.Method} {request.RequestUri!.AbsolutePath}");
            if (request.Method == HttpMethod.Get && request.RequestUri.AbsolutePath is "/drive/v3/about" or "/v1/disk")
            {
                var access = request.Headers.Authorization?.Parameter ?? throw new InvalidOperationException("Missing synthetic authorization.");
                var identity = accountIdentity is null ? access : accountIdentity(access);
                return Task.FromResult(request.RequestUri.AbsolutePath == "/drive/v3/about"
                    ? Json(JsonSerializer.Serialize(new { user = new { permissionId = identity } }))
                    : Json(JsonSerializer.Serialize(new { user = new { uid = identity } })));
            }
            return send(request, cancellationToken);
        }
    }

    private sealed class SyntheticReader(byte[]? content = null) : IRcloneRunner
    {
        public string Account { get; set; } = "synthetic";
        public string RootFolderId { get; set; } = "";
        public int ReadCount { get; private set; }
        public Task<RcloneResponse> RunAsync(IReadOnlyList<string> args, CancellationToken token, string? input = null, Action<long>? transferred = null)
        {
            var output = args[0] switch
            {
                "about" => """{"free":100000}""",
                "lsjson" => """{"IsDir":true,"ID":"folder-id"}""",
                "config" => JsonSerializer.Serialize(new
                {
                    google = new { type = "drive", scope = "drive", token = JsonSerializer.Serialize(new { access_token = Account }), root_folder_id = RootFolderId },
                    yandex = new { type = "yandex", token = JsonSerializer.Serialize(new { access_token = Account }) }
                }),
                _ => throw new InvalidOperationException("Unexpected Rclone operation.")
            };
            return Task.FromResult(new RcloneResponse(0, output, RcloneFailure.None));
        }
        public async Task ReadFileAsync(RemoteLocation source, Func<Stream, CancellationToken, Task> consume, CancellationToken token)
        {
            Assert.Equal("source", source.Name);
            ReadCount++;
            using var stream = new MemoryStream(content ?? Payload, writable: false);
            await consume(stream, token);
        }
    }

    [Fact]
    public async Task QuotaOnIntermediateChunkBlocksWithoutRetry()
    {
        var bytes = new byte[1024 * 1024 + 1];
        var reader = new SyntheticReader(bytes);
        var handler = new Handler((request, token) =>
        {
            var uri = request.RequestUri!;
            if (uri.AbsolutePath.EndsWith("/generateIds")) return Task.FromResult(Json("""{"ids":["new-id"]}"""));
            if (uri.AbsolutePath.EndsWith("/new-id")) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            if (request.Method == HttpMethod.Get) return Task.FromResult(Folder());
            if (request.Method == HttpMethod.Post)
            {
                var initialized = new HttpResponseMessage(HttpStatusCode.OK);
                initialized.Headers.Location = new Uri("https://www.googleapis.com/upload/drive/v3/files?upload_id=synthetic");
                return Task.FromResult(initialized);
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden)
            {
                Content = new StringContent("""{"error":{"errors":[{"reason":"storageQuotaExceeded"}]}}""")
            });
        });
        var ex = await Assert.ThrowsAsync<RcloneException>(() => Publisher(handler, reader).PublishAsync(new("google", "drive", "drive"), Planned("google") with { Length = bytes.Length }, 1, _ => { }, () => { }, CancellationToken.None));
        Assert.Equal(RcloneFailure.Quota, ex.Failure);
        Assert.Equal(1, reader.ReadCount);
    }

    [Fact]
    public async Task PublisherUsesCurrentAccountAfterExternalConfigChange()
    {
        var reader = new SyntheticReader();
        var seen = new List<string>();
        var handler = new Handler((request, token) =>
        {
            var uri = request.RequestUri!;
            if (uri.AbsolutePath.EndsWith("/generateIds")) return Task.FromResult(Json("""{"ids":["new-id"]}"""));
            if (request.Method == HttpMethod.Get) return Task.FromResult(Folder());
            if (request.Method == HttpMethod.Post)
            {
                var initialized = new HttpResponseMessage(HttpStatusCode.OK);
                initialized.Headers.Location = new Uri("https://www.googleapis.com/upload/drive/v3/files?upload_id=synthetic");
                return Task.FromResult(initialized);
            }
            seen.Add(request.Headers.Authorization!.Parameter!);
            return Task.FromResult(Json("""{"id":"new-id"}"""));
        });
        var publisher = Publisher(handler, reader);
        var config = Path.Combine(_root, "synthetic.conf");
        var connections = new CloudConnections(reader, config);
        foreach (var account in new[] { "test-a", "test-b" })
        {
            reader.Account = account;
            File.WriteAllText(config, (await reader.RunAsync(["config", "dump"], default)).Output);
            var destination = await connections.RequireAsync("google", default);
            await publisher.PublishAsync(destination, Planned("google") with { DestinationPath = $"rclone://google/target/{account}.txt" }, 1, _ => { }, () => { }, default);
        }
        Assert.Equal(new[] { "test-a", "test-b" }, seen);
    }

    [Theory]
    [InlineData("google", "drive", "drive")]
    [InlineData("yandex", "yandex", "")]
    public async Task DifferentAccountCannotCreateDirectoriesOrUploadAgainstReviewedBinding(string name, string provider, string scope)
    {
        var reader = new SyntheticReader { Account = "account-a" };
        var handler = new Handler((_, _) => throw new InvalidOperationException("A changed account must not reach any destination write."));
        var publisher = Publisher(handler, reader);
        var destination = new CloudConnection(name, provider, scope);
        var binding = await publisher.GetAccountBindingAsync(destination, default);
        Assert.Equal(64, binding.Length);
        Assert.DoesNotContain("account-a", binding);
        reader.Account = "account-b";
        var directoryError = await Assert.ThrowsAsync<IOException>(() => publisher.EnsureDirectoryAsync(destination,
            new RemoteLocation(name, "target"), binding, default));
        var uploadError = await Assert.ThrowsAsync<IOException>(() => publisher.PublishAsync(destination,
            Planned(name), 1, _ => { }, () => { }, default, binding));
        Assert.Contains("account or root changed", directoryError.Message);
        Assert.Contains("account or root changed", uploadError.Message);
        Assert.Equal(0, reader.ReadCount);
        Assert.All(handler.Requests, request => Assert.StartsWith("GET ", request));
    }

    [Fact]
    public async Task TokenRotationForTheSameAccountKeepsReviewedBindingAndUsesNewCredential()
    {
        var reader = new SyntheticReader { Account = "old-access-token" };
        var handler = new Handler((request, _) =>
        {
            Assert.Equal("new-access-token", request.Headers.Authorization!.Parameter);
            var uri = request.RequestUri!;
            if (uri.AbsolutePath.EndsWith("/generateIds")) return Task.FromResult(Json("""{"ids":["new-id"]}"""));
            if (request.Method == HttpMethod.Get) return Task.FromResult(Folder());
            if (request.Method == HttpMethod.Post)
            {
                var initialized = new HttpResponseMessage(HttpStatusCode.OK);
                initialized.Headers.Location = new Uri("https://www.googleapis.com/upload/drive/v3/files?upload_id=synthetic");
                return Task.FromResult(initialized);
            }
            return Task.FromResult(Json("""{"id":"new-id"}"""));
        }, _ => "stable-provider-account-id");
        var publisher = Publisher(handler, reader);
        var destination = new CloudConnection("google", "drive", "drive");
        var binding = await publisher.GetAccountBindingAsync(destination, default);
        reader.Account = "new-access-token";
        Assert.Equal(binding, await publisher.GetAccountBindingAsync(destination, default));
        await publisher.PublishAsync(destination, Planned("google"), 1, _ => { }, () => { }, default, binding);
        Assert.Equal(1, reader.ReadCount);
    }

    [Fact]
    public async Task ChangedRootInSameAccountRequiresNewReview()
    {
        var reader = new SyntheticReader { Account = "same-account", RootFolderId = "root-a" };
        var handler = new Handler((_, _) => throw new InvalidOperationException("Unexpected destination operation."));
        var publisher = Publisher(handler, reader);
        var destination = new CloudConnection("google", "drive", "drive");
        var binding = await publisher.GetAccountBindingAsync(destination, default);
        reader.RootFolderId = "root-b";
        var error = await Assert.ThrowsAsync<IOException>(() => publisher.PublishAsync(destination, Planned("google"), 1,
            _ => { }, () => { }, default, binding));
        Assert.Contains("account or root changed", error.Message);
        Assert.Equal(0, reader.ReadCount);
    }

    [Fact]
    public async Task ShortYandexSourceDoesNotRetryAsAnHttpTransportFailure()
    {
        var reader = new SyntheticReader([]);
        var handler = new Handler(async (request, ct) =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/upload"))
                return Json("""{"href":"https://uploader.dst.yandex.net/upload-target/synthetic"}""");
            Assert.Equal("uploader.dst.yandex.net", request.RequestUri.Host);
            await request.Content!.ReadAsByteArrayAsync(ct);
            return new HttpResponseMessage(HttpStatusCode.Created);
        });
        var retries = 0;
        await Assert.ThrowsAnyAsync<EndOfStreamException>(() => Publisher(handler, reader).PublishAsync(new("yandex", "yandex", ""),
            Planned("yandex"), 1, _ => { }, () => retries++, default));
        Assert.Equal(1, reader.ReadCount);
        Assert.Equal(0, retries);
        Assert.DoesNotContain(handler.Requests, request => request.Contains("/move", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AccountChangeDuringRetryCannotContinuePreviouslyCreatedUploadSession()
    {
        var reader = new SyntheticReader { Account = "original-account" };
        var uploads = 0;
        var handler = new Handler((request, _) =>
        {
            Assert.Equal("original-account", request.Headers.Authorization!.Parameter);
            var uri = request.RequestUri!;
            if (uri.AbsolutePath.EndsWith("/generateIds")) return Task.FromResult(Json("""{"ids":["new-id"]}"""));
            if (request.Method == HttpMethod.Get) return Task.FromResult(Folder());
            if (request.Method == HttpMethod.Post)
            {
                var initialized = new HttpResponseMessage(HttpStatusCode.OK);
                initialized.Headers.Location = new Uri("https://www.googleapis.com/upload/drive/v3/files?upload_id=synthetic");
                return Task.FromResult(initialized);
            }
            uploads++;
            reader.Account = "changed-account";
            var failed = new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            failed.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.Zero);
            return Task.FromResult(failed);
        });
        var publisher = Publisher(handler, reader);
        var destination = new CloudConnection("google", "drive", "drive");
        var binding = await publisher.GetAccountBindingAsync(destination, default);
        var error = await Assert.ThrowsAsync<IOException>(() => publisher.PublishAsync(destination, Planned("google"), 1,
            _ => { }, () => { }, default, binding));
        Assert.Contains("account or root changed", error.Message);
        Assert.Equal(1, uploads);
        Assert.Equal(1, reader.ReadCount);
    }

    [Fact]
    public async Task MissingAccountIdentityFailsBeforeAnyPayloadOrDestinationWrites()
    {
        var reader = new SyntheticReader();
        var handler = new Handler((_, _) => throw new InvalidOperationException("Unexpected destination request."), _ => null);
        var publisher = Publisher(handler, reader);
        var error = await Assert.ThrowsAsync<IOException>(() => publisher.PublishAsync(new("google", "drive", "drive"),
            Planned("google"), 1, _ => { }, () => { }, default));
        Assert.Contains("account identity is unavailable", error.Message);
        Assert.Equal(0, reader.ReadCount);
        Assert.Single(handler.Requests);
    }

    [Theory]
    [InlineData("google", "drive", "drive")]
    [InlineData("yandex", "yandex", "")]
    public async Task FolderCreationUsesTheVerifiedTokenEvenIfConfigChangesAfterIdentityQuery(string name, string provider, string scope)
    {
        var reader = new SyntheticReader { Account = "reviewed" };
        var created = false;
        var handler = new Handler(async (request, ct) =>
        {
            Assert.Equal("reviewed", request.Headers.Authorization!.Parameter);
            if (provider == "drive")
            {
                if (request.RequestUri!.AbsolutePath.EndsWith("/generateIds")) return Json("""{"ids":["folder-id"]}""");
                if (request.Method == HttpMethod.Get) return created ? Folder() : Json("""{"files":[]}""");
                Assert.Equal(HttpMethod.Post, request.Method);
                using var metadata = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
                Assert.Equal("application/vnd.google-apps.folder", metadata.RootElement.GetProperty("mimeType").GetString());
                created = true;
                return Json("""{"id":"folder-id"}""");
            }
            Assert.Equal(HttpMethod.Put, request.Method);
            Assert.Equal("disk:/target", ParseQuery(request.RequestUri!)["path"]);
            created = true;
            return new HttpResponseMessage(HttpStatusCode.Created);
        }, access => { reader.Account = "changed-after-identity"; return access; });
        var publisher = Publisher(handler, reader);
        var destination = new CloudConnection(name, provider, scope);
        var binding = await publisher.GetAccountBindingAsync(destination, default);
        reader.Account = "reviewed";
        await publisher.EnsureDirectoryAsync(destination, new(name, "target"), binding, default);
        Assert.True(created);
    }

    public void Dispose() => Directory.Delete(_root, true);
}
