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
        Assert.Single(handler.Requests);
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

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        public List<string> Requests { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add($"{request.Method} {request.RequestUri!.AbsolutePath}");
            return send(request, cancellationToken);
        }
    }

    private sealed class SyntheticReader(byte[]? content = null) : IRcloneRunner
    {
        public int ReadCount { get; private set; }
        public Task<RcloneResponse> RunAsync(IReadOnlyList<string> args, CancellationToken token, string? input = null, Action<long>? transferred = null)
        {
            var output = args[0] switch
            {
                "about" => """{"free":100000}""",
                "lsjson" => """{"IsDir":true,"ID":"folder-id"}""",
                "config" => """{"google":{"type":"drive","scope":"drive","token":"{\"access_token\":\"synthetic\"}"},"yandex":{"type":"yandex","token":"{\"access_token\":\"synthetic\"}"}}""",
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

    public void Dispose() => Directory.Delete(_root, true);
}
