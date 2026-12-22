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
        Assert.Equal(3, handler.Requests.Count);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(64)]
    public async Task GoogleResumablePublicationStreamsBoundedChunksAndRequiresAcknowledgment(int chunkMiB)
    {
        var chunkSize = chunkMiB * 1024 * 1024;
        var bytes = new byte[chunkSize + 15];
        Array.Fill(bytes, (byte)17);
        var reader = new SyntheticReader(bytes);
        var uploaded = 0;
        var chunks = new List<int>();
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
            Assert.InRange(chunk.Length, 1, chunkSize);
            chunks.Add(chunk.Length);
            Assert.Equal(new ContentRangeHeaderValue(uploaded, uploaded + chunk.Length - 1, bytes.Length), request.Content.Headers.ContentRange);
            uploaded += chunk.Length;
            if (uploaded == bytes.Length) return Json("""{"id":"new-id"}""");
            var incomplete = new HttpResponseMessage((HttpStatusCode)308);
            Assert.True(incomplete.Headers.TryAddWithoutValidation("Range", $"bytes=0-{uploaded - 1}"));
            return incomplete;
        });
        await Publisher(handler, reader).PublishAsync(new("google", "drive", "drive"), Planned("google") with { Length = bytes.Length }, chunkMiB,
            _ => { }, () => { }, CancellationToken.None);
        Assert.Equal(bytes.Length, uploaded);
        Assert.Equal(new[] { chunkSize, 15 }, chunks);
    }

    [Fact]
    public async Task DoubleBufferedGoogleUploadOverlapsReadsAndKeepsChunkContentsIntact()
    {
        const int chunkSize = 1024 * 1024;
        var bytes = new byte[2 * chunkSize + 17];
        bytes.AsSpan(0, chunkSize).Fill(11);
        bytes.AsSpan(chunkSize, chunkSize).Fill(22);
        bytes.AsSpan(2 * chunkSize).Fill(33);
        var gated = new GatedSourceStream(bytes, chunkSize);
        var reader = new SyntheticReader(bytes) { OpenStream = () => gated };
        var uploaded = 0;
        var handler = new Handler(async (request, token) =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/generateIds")) return Json("""{"ids":["new-id"]}""");
            if (request.Method == HttpMethod.Get) return Folder();
            if (request.Method == HttpMethod.Post)
            {
                var initialized = new HttpResponseMessage(HttpStatusCode.OK);
                initialized.Headers.Location = new Uri("https://www.googleapis.com/upload/drive/v3/files?upload_id=synthetic");
                return initialized;
            }
            if (uploaded == 0)
            {
                // Both sides would deadlock without starting the second source read
                // before this upload. Finish that read while the first buffer is still owned by HTTP.
                await gated.SecondReadStarted.Task.WaitAsync(token);
                gated.AllowSecondRead.TrySetResult();
                await gated.SecondReadFinished.Task.WaitAsync(token);
            }
            var chunk = await request.Content!.ReadAsByteArrayAsync(token);
            Assert.True(chunk.AsSpan().SequenceEqual(bytes.AsSpan(uploaded, chunk.Length)));
            Assert.Equal(new ContentRangeHeaderValue(uploaded, uploaded + chunk.Length - 1, bytes.Length), request.Content.Headers.ContentRange);
            uploaded += chunk.Length;
            if (uploaded == bytes.Length) return Json("""{"id":"new-id"}""");
            var acknowledgment = new HttpResponseMessage((HttpStatusCode)308);
            acknowledgment.Headers.TryAddWithoutValidation("Range", $"bytes=0-{uploaded - 1}");
            return acknowledgment;
        });
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var progress = new List<long>();
        await Publisher(handler, reader).PublishAsync(new("google", "drive", "drive"), Planned("google") with { Length = bytes.Length }, 1,
            progress.Add, () => { }, timeout.Token, doubleBuffered: true);
        Assert.Equal(bytes.Length, uploaded);
        Assert.Equal(new long[] { chunkSize, 2 * chunkSize, bytes.Length }, progress);
    }

    [Fact]
    public async Task DoubleBufferedUploadCancelsOutstandingReadAndPreservesProviderFailure()
    {
        const int chunkSize = 1024 * 1024;
        var bytes = new byte[2 * chunkSize];
        var gated = new GatedSourceStream(bytes, chunkSize);
        var reader = new SyntheticReader(bytes) { OpenStream = () => gated };
        var handler = new Handler(async (request, token) =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/generateIds")) return Json("""{"ids":["new-id"]}""");
            if (request.Method == HttpMethod.Get) return Folder();
            if (request.Method == HttpMethod.Post)
            {
                var initialized = new HttpResponseMessage(HttpStatusCode.OK);
                initialized.Headers.Location = new Uri("https://www.googleapis.com/upload/drive/v3/files?upload_id=synthetic");
                return initialized;
            }
            await gated.SecondReadStarted.Task.WaitAsync(token);
            return new HttpResponseMessage(HttpStatusCode.Forbidden)
            {
                Content = new StringContent("""{"error":{"errors":[{"reason":"storageQuotaExceeded"}]}}""")
            };
        });
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var exception = await Assert.ThrowsAsync<RcloneException>(() => Publisher(handler, reader).PublishAsync(new("google", "drive", "drive"),
            Planned("google") with { Length = bytes.Length }, 1, _ => { }, () => { }, timeout.Token, doubleBuffered: true));
        Assert.Equal(RcloneFailure.Quota, exception.Failure);
        Assert.True(gated.SecondReadCanceled.Task.IsCompletedSuccessfully);
        Assert.Equal(1, reader.ReadCount);
        Assert.False(timeout.IsCancellationRequested);
    }

    [Theory]
    [InlineData(10)]
    [InlineData(30)]
    public async Task DoubleBufferedGoogleUploadNeverPublishesAnInvalidFinalChunk(int actualTail)
    {
        const int chunkSize = 1024 * 1024;
        var reader = new SyntheticReader(new byte[chunkSize + actualTail]);
        var writes = 0;
        var handler = new Handler((request, _) =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/generateIds")) return Task.FromResult(Json("""{"ids":["new-id"]}"""));
            if (request.Method == HttpMethod.Get) return Task.FromResult(Folder());
            if (request.Method == HttpMethod.Post)
            {
                var initialized = new HttpResponseMessage(HttpStatusCode.OK);
                initialized.Headers.Location = new Uri("https://www.googleapis.com/upload/drive/v3/files?upload_id=synthetic");
                return Task.FromResult(initialized);
            }
            Assert.Equal(1, ++writes);
            Assert.Equal(new ContentRangeHeaderValue(0, chunkSize - 1, chunkSize + 15), request.Content!.Headers.ContentRange);
            var acknowledgment = new HttpResponseMessage((HttpStatusCode)308);
            acknowledgment.Headers.TryAddWithoutValidation("Range", $"bytes=0-{chunkSize - 1}");
            return Task.FromResult(acknowledgment);
        });
        await Assert.ThrowsAnyAsync<IOException>(() => Publisher(handler, reader).PublishAsync(new("google", "drive", "drive"),
            Planned("google") with { Length = chunkSize + 15 }, 1, _ => { }, () => { }, default, doubleBuffered: true));
        Assert.Equal(1, writes);
    }

    [Fact]
    public async Task DoubleBufferedYandexUploadPublishesExactStagedContent()
    {
        const int chunkSize = 1024 * 1024;
        var bytes = new byte[chunkSize + 23];
        bytes.AsSpan(0, chunkSize).Fill(37);
        bytes.AsSpan(chunkSize).Fill(58);
        var hash = Convert.ToHexString(MD5.HashData(bytes)).ToLowerInvariant();
        var gated = new GatedSourceStream(bytes, chunkSize);
        var reader = new SyntheticReader(bytes) { OpenStream = () => gated };
        var uploaded = false;
        var published = false;
        string? stage = null;
        var handler = new Handler(async (request, token) =>
        {
            var uri = request.RequestUri!;
            if (uri.Host == "uploader.dst.yandex.net")
            {
                var receiving = request.Content!.ReadAsByteArrayAsync(token);
                await gated.SecondReadStarted.Task.WaitAsync(token);
                gated.AllowSecondRead.TrySetResult();
                Assert.True((await receiving).AsSpan().SequenceEqual(bytes));
                uploaded = true;
                return new HttpResponseMessage(HttpStatusCode.Created);
            }
            var query = ParseQuery(uri);
            if (uri.AbsolutePath.EndsWith("/upload"))
            {
                stage = query["path"];
                return Json("""{"href":"https://uploader.dst.yandex.net/upload-target/synthetic"}""");
            }
            if (uri.AbsolutePath.EndsWith("/move"))
            {
                Assert.True(uploaded);
                Assert.Equal(stage, query["from"]);
                Assert.Equal("false", query["overwrite"]);
                published = true;
                return new HttpResponseMessage(HttpStatusCode.Created);
            }
            Assert.Equal(stage, query["path"]);
            return Json(JsonSerializer.Serialize(new { type = "file", size = bytes.Length, md5 = hash }));
        });
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await Publisher(handler, reader).PublishAsync(new("yandex", "yandex", ""), Planned("yandex") with
        {
            Length = bytes.Length, SourceHashes = new Dictionary<string, string> { ["md5"] = hash }
        }, 1, _ => { }, () => { }, timeout.Token, doubleBuffered: true);
        Assert.True(published);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CopyBatchesIdsAndStreamsSmallFilesWithoutChildProcesses(bool yandex)
    {
        var reader = new SyntheticReader();
        var ids = new System.Collections.Concurrent.ConcurrentBag<string>();
        var handler = new Handler(async (request, ct) =>
        {
            var uri = request.RequestUri!;
            if (uri.AbsolutePath == "/drive/v3/files") return Folder();
            if (uri.AbsolutePath.EndsWith("/generateIds"))
            {
                Assert.Equal("32", ParseQuery(uri)["count"]);
                return Json(JsonSerializer.Serialize(new { ids = Enumerable.Range(0, 32).Select(i => $"id-{i}") }));
            }
            if (uri.AbsolutePath.EndsWith("/download"))
            {
                Assert.Equal("synthetic", request.Headers.Authorization?.Parameter);
                Assert.StartsWith("disk:/", ParseQuery(uri)["path"]);
                return Json("""{"href":"https://downloader.disk.yandex.ru/sample"}""");
            }
            if (request.Method == HttpMethod.Get)
            {
                if (yandex)
                {
                    Assert.Null(request.Headers.Authorization);
                    Assert.Equal("downloader.disk.yandex.ru", uri.Host);
                }
                else
                {
                    Assert.Equal("synthetic-source", request.Headers.Authorization?.Parameter);
                    Assert.Equal("media", ParseQuery(uri)["alt"]);
                }
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Payload) };
            }
            Assert.Equal("multipart", ParseQuery(uri)["uploadType"]);
            var parts = Assert.IsType<MultipartContent>(request.Content).ToArray();
            using var json = JsonDocument.Parse(await parts[0].ReadAsStringAsync(ct));
            ids.Add(json.RootElement.GetProperty("id").GetString()!);
            Assert.Equal(Payload, await parts[1].ReadAsByteArrayAsync(ct));
            return Json("{}");
        });
        var publisher = Publisher(handler, reader);
        var dest = new CloudConnection("google", "drive", "drive");
        var source = yandex ? new CloudConnection("yandex", "yandex", "") : new CloudConnection("source", "drive", "drive.readonly");
        var copy = publisher.ForCopy(source);
        var binding = await publisher.GetAccountBindingAsync(dest, default);
        var sourceBinding = await publisher.GetAccountBindingAsync(source, default);
        handler.Requests.Clear();
        // Optional synthetic pacing benchmark. Normal CI exercises the same path without sleeping.
        var profile = Environment.GetEnvironmentVariable("DRIVEMOVER_SYNTHETIC_PROFILE");
        var (api, parallel, buffer) = profile switch
        {
            "4" => (4, 4, 64),
            "8" => (8, 6, 32),
            "12" => (12, 8, 16),
            _ => (0, 16, 1)
        };
        using var limits = DriveMover.Application.TransferLimits.Begin(new("a", "b", buffer,
            ParallelTransfers: parallel, MemoryBudgetMiB: 512, ApiRequestsPerSecond: api));
        Task Send(int n) => copy.PublishAsync(dest, Planned("google") with
        {
            SourcePath = $"rclone://{source.Name}/file{n}",
            DestinationPath = $"rclone://google/target/file{n}",
            SourceObjectId = yandex ? null : $"file-{n}"
        }, buffer, _ => { }, () => { }, default, binding, sourceBinding);
        await Parallel.ForEachAsync(Enumerable.Range(0, 16), new ParallelOptions { MaxDegreeOfParallelism = parallel },
            async (n, _) => await Send(n));
        Assert.Equal(yandex ? 52 : 36, handler.Requests.Count);
        Assert.Equal(16, ids.Distinct().Count());
        Assert.Equal(16 * Payload.Length, DriveMover.Application.TransferLimits.Sent);
        Assert.Equal(0, reader.ReadCount);
        Assert.Single(handler.Requests, path => path.EndsWith("/generateIds"));
        Assert.Single(handler.Requests, path => path == "GET /drive/v3/files");
        Assert.Equal(2, handler.Requests.Count(path => path.EndsWith("/about") || path.EndsWith("/disk")));
        reader.Account = "replacement";
        File.WriteAllText(Path.Combine(_root, "synthetic.conf"), "changed");
        await Assert.ThrowsAsync<IOException>(() => Send(17));
        Assert.Equal(16, ids.Count);
    }

    [Fact]
    public async Task MovedFolderStopsMultipartRetryBeforeSecondWrite()
    {
        var writes = 0;
        var handler = new Handler((request, ct) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/drive/v3/files")
                return Task.FromResult(writes == 0 ? Folder() :
                    Json("""{"files":[{"id":"moved","mimeType":"application/vnd.google-apps.folder"}]}"""));
            if (path.EndsWith("/generateIds")) return Task.FromResult(Json("""{"ids":["reserved"]}"""));
            if (path.EndsWith("/file-id"))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Payload) });
            Assert.Equal(HttpMethod.Post, request.Method);
            writes++;
            var failure = new HttpResponseMessage(HttpStatusCode.InternalServerError);
            failure.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.Zero);
            return Task.FromResult(failure);
        });
        var copy = Publisher(handler, new()).ForCopy(new("source", "drive", "drive.readonly"));
        var error = await Assert.ThrowsAsync<RcloneException>(() => copy.PublishAsync(new("google", "drive", "drive"),
            Planned("google") with { SourceObjectId = "file-id" }, 1, _ => { }, () => { }, default));
        Assert.Equal(RcloneFailure.Conflict, error.Failure);
        Assert.Equal(1, writes);
    }

    [Fact]
    public async Task SignedDownloadRejectsOffProviderHostBeforeReadingOrUploading()
    {
        var handler = new Handler((request, ct) => Task.FromResult(request.RequestUri!.AbsolutePath switch
        {
            "/drive/v3/files" => Folder(),
            "/drive/v3/files/generateIds" => Json("""{"ids":["reserved"]}"""),
            "/v1/disk/resources/download" => Json("""{"href":"https://yandex.ru.invalid/file"}"""),
            _ => throw new InvalidOperationException("Unexpected provider call.")
        }));
        var copy = Publisher(handler, new()).ForCopy(new("yandex", "yandex", ""));
        await Assert.ThrowsAsync<IOException>(() => copy.PublishAsync(new("google", "drive", "drive"),
            Planned("google") with { SourcePath = "rclone://yandex/file.txt" }, 1, _ => { }, () => { }, default));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task YandexLinkForbiddenUsesBoundPipeOncePerFileWithoutRetryingTheLink(bool overdraft)
    {
        var reader = new SyntheticReader();
        var uploads = 0;
        var handler = new Handler(async (request, ct) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/drive/v3/files") return Folder();
            if (path.EndsWith("/generateIds")) return Json("""{"ids":["one","two"]}""");
            if (path.EndsWith("/download")) return new HttpResponseMessage(HttpStatusCode.Forbidden)
            {
                Content = new StringContent(overdraft ? """{"error":"DiskAPIDisabledForOverdraftUserError"}""" : "{}")
            };
            Assert.Equal("/upload/drive/v3/files", path);
            var parts = Assert.IsType<MultipartContent>(request.Content).ToArray();
            Assert.Equal(Payload, await parts[1].ReadAsByteArrayAsync(ct));
            uploads++;
            return Json("{}");
        });
        var copy = Publisher(handler, reader).ForCopy(new("yandex", "yandex", ""));
        using var limits = DriveMover.Application.TransferLimits.Begin(new("a", "b"));
        for (var n = 0; n < 2; n++)
            await copy.PublishAsync(new("google", "drive", "drive"), Planned("google") with
            {
                SourcePath = $"rclone://yandex/test{n}",
                DestinationPath = $"rclone://google/target/test{n}"
            }, 1, _ => { }, () => Assert.Fail("Unexpected retry"), default);
        Assert.Equal(overdraft, DriveMover.Application.TransferLimits.SourceStorageRestricted);
        Assert.Single(handler.Requests, path => path.EndsWith("/download"));
        Assert.Equal(2, reader.ReadCount);
        Assert.Equal(2, uploads);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PreparedFileIsCheckedBeforePublicationAndConsumedOnlyOnce(bool matches)
    {
        var reader = new SyntheticReader();
        var uploads = 0;
        var handler = new Handler(async (request, ct) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/drive/v3/files") return Folder();
            if (path.EndsWith("/generateIds")) return Json("""{"ids":["one"]}""");
            if (path.EndsWith("/download")) return new HttpResponseMessage(HttpStatusCode.Forbidden);
            Assert.Equal("/upload/drive/v3/files", path);
            var parts = Assert.IsType<MultipartContent>(request.Content).ToArray();
            Assert.Equal(Payload, await parts[1].ReadAsByteArrayAsync(ct));
            uploads++;
            return Json("{}");
        });
        var source = new CloudConnection("yandex", "yandex", "");
        var copy = (CloudPublisher)Publisher(handler, reader).ForCopy(source);
        var binding = await copy.GetAccountBindingAsync(source, default);
        var file = Planned("google") with { SourcePath = "rclone://yandex/test",
            SourceHashes = new Dictionary<string, string> { ["md5"] = matches ? Hash : "changed" } };
        if (!matches)
        {
            await Assert.ThrowsAsync<IOException>(() => copy.PrefetchAsync(file, binding, default));
            Assert.Equal(0, uploads);
            return;
        }
        var bytes = await copy.PrefetchAsync(file, binding, default);
        Assert.Equal(Payload, bytes);
        await copy.PublishPreparedAsync(new("google", "drive", "drive"), file, 1, _ => { }, () => { },
            default, null, binding, true, bytes);
        Assert.Equal(1, uploads);
        Assert.Equal(1, reader.ReadCount);
    }

    [Fact]
    public async Task OverCapacitySourceSkipsDownloadLinkBeforeAnyForbiddenResponse()
    {
        var reader = new SyntheticReader();
        var handler = new Handler((request, ct) => throw new InvalidOperationException("Unexpected REST download."), overCapacity: true);
        var source = new CloudConnection("yandex", "yandex", "");
        var copy = (CloudPublisher)Publisher(handler, reader).ForCopy(source);
        using var limits = DriveMover.Application.TransferLimits.Begin(new("a", "b"));
        var binding = await copy.GetAccountBindingAsync(source, default);
        var file = Planned("google") with { SourcePath = "rclone://yandex/test" };
        Assert.Equal(Payload, await copy.PrefetchAsync(file, binding, default));
        Assert.True(DriveMover.Application.TransferLimits.SourceStorageRestricted);
        Assert.Equal(1, reader.ReadCount);
        Assert.DoesNotContain(handler.Requests, request => request.EndsWith("/download"));
    }

    private sealed class GatedSourceStream(byte[] bytes, int chunkSize) : MemoryStream(bytes, writable: false)
    {
        public TaskCompletionSource SecondReadStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource AllowSecondRead { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource SecondReadFinished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource SecondReadCanceled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (Position != chunkSize) return await base.ReadAsync(buffer, cancellationToken);
            SecondReadStarted.TrySetResult();
            try { await AllowSecondRead.Task.WaitAsync(cancellationToken); }
            catch (OperationCanceledException) { SecondReadCanceled.TrySetResult(); throw; }
            var count = await base.ReadAsync(buffer, cancellationToken);
            SecondReadFinished.TrySetResult();
            return count;
        }
    }

    private static Dictionary<string, string> ParseQuery(Uri uri) => uri.Query.TrimStart('?')
        .Split('&', StringSplitOptions.RemoveEmptyEntries)
        .Select(item => item.Split('=', 2)).ToDictionary(item => Uri.UnescapeDataString(item[0]), item => Uri.UnescapeDataString(item[1]));

    private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK)
        { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static HttpResponseMessage Folder() => Json("""{"files":[{"id":"folder-id","mimeType":"application/vnd.google-apps.folder"}]}""");

    [Fact]
    public async Task GoogleFolderPreparationBatchesSiblingsAndChecksIndependentParentsConcurrently()
    {
        var reader = new SyntheticReader();
        var lookups = new System.Collections.Concurrent.ConcurrentBag<string>();
        var independent = 0;
        var bothParents = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var handler = new Handler(async (request, token) =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            var query = ParseQuery(request.RequestUri!)["q"];
            lookups.Add(query);
            if (query.StartsWith("'root'", StringComparison.Ordinal))
                return Json("""{"files":[{"name":"a","id":"a-id","mimeType":"application/vnd.google-apps.folder"},{"name":"b","id":"b-id","mimeType":"application/vnd.google-apps.folder"}]}""");
            Assert.True(query.StartsWith("'a-id'", StringComparison.Ordinal) || query.StartsWith("'b-id'", StringComparison.Ordinal));
            if (Interlocked.Increment(ref independent) == 2) bothParents.TrySetResult();
            await bothParents.Task.WaitAsync(token);
            return Json("""{"files":[{"name":"one","id":"one-id","mimeType":"application/vnd.google-apps.folder"},{"name":"two","id":"two-id","mimeType":"application/vnd.google-apps.folder"}]}""");
        });
        var publisher = Publisher(handler, reader);
        var connection = new CloudConnection("google", "drive", "drive");
        var binding = await publisher.GetAccountBindingAsync(connection, timeout.Token);
        var paths = new[] { "", "a", "b", "a/one", "a/two", "b/one", "b/two" }.Select(path => new RemoteLocation("google", path)).ToArray();
        var completed = 0;
        await publisher.PrepareDirectoriesAsync(connection, paths, binding, 2, () => Interlocked.Increment(ref completed), timeout.Token);
        Assert.Equal(paths.Length, completed);
        Assert.Equal(3, lookups.Count);
        Assert.Equal(2, independent);
    }

    [Fact]
    public async Task PersistentFolderReservationSurvivesInterruptionAndIsRevalidatedBeforeCreation()
    {
        var reader = new SyntheticReader();
        var cache = Path.Combine(_root, "folder-metadata.json");
        var config = Path.Combine(_root, "synthetic.conf");
        File.WriteAllText(config, "");
        var generated = 0;
        var created = false;
        var interrupted = true;
        var handler = new Handler(async (request, token) =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/generateIds"))
            {
                generated++;
                return Json("""{"ids":["reserved-id"]}""");
            }
            if (request.Method == HttpMethod.Get)
                return created ? Json("""{"files":[{"id":"reserved-id","mimeType":"application/vnd.google-apps.folder"}]}""") : Json("""{"files":[]}""");
            Assert.Equal(HttpMethod.Post, request.Method);
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
            Assert.Equal("reserved-id", body.RootElement.GetProperty("id").GetString());
            if (interrupted) throw new OperationCanceledException();
            created = true;
            return Json("""{"id":"reserved-id"}""");
        });
        var client = new HttpClient(handler);
        CloudPublisher Open() => new(reader, new CloudConnections(reader, config), client, () => cache);
        var destination = new CloudConnection("google", "drive", "drive");
        var first = Open();
        var binding = await first.GetAccountBindingAsync(destination, default);
        RemoteLocation[] folders = [new("google", "sensitive-folder-name")];
        await Assert.ThrowsAsync<OperationCanceledException>(() => first.PrepareDirectoriesAsync(destination, folders, binding, 1, () => { }, default));
        var stored = await File.ReadAllTextAsync(cache);
        Assert.DoesNotContain("sensitive-folder-name", stored);
        Assert.Contains("reserved-id", stored);
        interrupted = false;
        await Open().PrepareDirectoriesAsync(destination, folders, binding, 1, () => { }, default);
        Assert.True(created);
        Assert.Equal(1, generated);
        Assert.Contains("\"Pending\":false", await File.ReadAllTextAsync(cache));
    }

    [Fact]
    public async Task BatchFolderPreparationRejectsDuplicateNamesBeforeCreatingChildren()
    {
        var reader = new SyntheticReader();
        var handler = new Handler((request, _) =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            return Task.FromResult(Json("""{"files":[{"name":"a","id":"a-id","mimeType":"application/vnd.google-apps.folder"},{"name":"a","id":"other-id","mimeType":"application/vnd.google-apps.folder"}]}"""));
        });
        var publisher = Publisher(handler, reader);
        var connection = new CloudConnection("google", "drive", "drive");
        var binding = await publisher.GetAccountBindingAsync(connection, default);
        var error = await Assert.ThrowsAsync<RcloneException>(() => publisher.PrepareDirectoriesAsync(connection,
            [new("google", "a"), new("google", "b")], binding, 2, () => { }, default));
        Assert.Equal(RcloneFailure.Conflict, error.Failure);
    }

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send,
        Func<string, string?>? accountIdentity = null, Func<string, string?>? appRootIdentity = null, bool overCapacity = false) : HttpMessageHandler
    {
        public List<string> Requests { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            lock (Requests) Requests.Add($"{request.Method} {request.RequestUri!.AbsolutePath}");
            if (request.Method == HttpMethod.Get && request.RequestUri.AbsolutePath is "/drive/v3/about" or "/v1/disk")
            {
                var access = request.Headers.Authorization?.Parameter ?? throw new InvalidOperationException("Missing synthetic authorization.");
                var identity = accountIdentity is null ? access : accountIdentity(access);
                return Task.FromResult(request.RequestUri.AbsolutePath == "/drive/v3/about"
                    ? Json(JsonSerializer.Serialize(new { user = new { permissionId = identity } }))
                    : Json(JsonSerializer.Serialize(new { user = new { uid = identity }, total_space = 100, used_space = overCapacity ? 101 : 20 })));
            }
            if (request.Method == HttpMethod.Get && request.RequestUri.AbsolutePath == "/v1/disk/resources" &&
                ParseQuery(request.RequestUri).GetValueOrDefault("path") == "app:/")
            {
                var access = request.Headers.Authorization?.Parameter ?? throw new InvalidOperationException("Missing synthetic authorization.");
                var identity = appRootIdentity is null ? "synthetic-application-root" : appRootIdentity(access);
                return Task.FromResult(Json(JsonSerializer.Serialize(new { type = "dir", resource_id = identity })));
            }
            return send(request, cancellationToken);
        }
    }

    private sealed class SyntheticReader(byte[]? content = null) : IRcloneRunner
    {
        public Func<Stream>? OpenStream { get; init; }
        public string Account { get; set; } = "synthetic";
        public string AppFolder { get; set; } = "false";
        public string RootFolderId { get; set; } = "";
        public string SourceRoot { get; set; } = "source-root";
        public string SourceAccount { get; set; } = "synthetic-source";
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
                    yandex = new { type = "yandex", app_folder = AppFolder, token = JsonSerializer.Serialize(new { access_token = Account }) },
                    source = new { type = "drive", scope = "drive.readonly", token = JsonSerializer.Serialize(new { access_token = SourceAccount }), root_folder_id = SourceRoot }
                }),
                _ => throw new InvalidOperationException("Unexpected Rclone operation.")
            };
            return Task.FromResult(new RcloneResponse(0, output, RcloneFailure.None));
        }
        public IRcloneRunner WithSnapshot(RcloneReadSnapshot snapshot) => new SyntheticBoundReader(this, snapshot);

        public Task ReadFileAsync(RemoteLocation source, Func<Stream, CancellationToken, Task> consume, CancellationToken token) =>
            throw new InvalidOperationException("Publication must use a bound source snapshot.");

        private sealed class SyntheticBoundReader(SyntheticReader owner, RcloneReadSnapshot snapshot) : IRcloneRunner
        {
            public IRcloneRunner WithSnapshot(RcloneReadSnapshot next) => throw new InvalidOperationException("Source is already bound.");
            public Task<RcloneResponse> RunAsync(IReadOnlyList<string> args, CancellationToken token, string? input = null, Action<long>? transferred = null) =>
                throw new InvalidOperationException("Synthetic publication only reads file content.");
            public async Task ReadFileAsync(RemoteLocation source, Func<Stream, CancellationToken, Task> consume, CancellationToken token)
            {
                Assert.Contains(snapshot.Name, new[] { "source", "yandex" });
                Assert.Equal(snapshot.Name, source.Name);
                owner.ReadCount++;
                using var stream = owner.OpenStream?.Invoke() ?? new MemoryStream(owner.Bytes, writable: false);
                await consume(stream, token);
            }
        }
        private byte[] Bytes => content ?? Payload;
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

    [Theory]
    [InlineData("1", true)]
    [InlineData("t", true)]
    [InlineData("T", true)]
    [InlineData("true", true)]
    [InlineData("True", true)]
    [InlineData("TRUE", true)]
    [InlineData("0", false)]
    [InlineData("f", false)]
    [InlineData("F", false)]
    [InlineData("false", false)]
    [InlineData("False", false)]
    [InlineData("FALSE", false)]
    public async Task YandexAppFolderUsesTheSameRootAsRclone(string setting, bool appFolder)
    {
        var reader = new SyntheticReader { AppFolder = setting };
        var handler = new Handler((request, _) =>
        {
            Assert.Equal(HttpMethod.Put, request.Method);
            Assert.Equal(appFolder ? "app:/target" : "disk:/target", ParseQuery(request.RequestUri!)["path"]);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Created));
        });
        var publisher = Publisher(handler, reader);
        var destination = new CloudConnection("yandex", "yandex", "");
        var binding = await publisher.GetAccountBindingAsync(destination, default);
        await publisher.EnsureDirectoryAsync(destination, new("yandex", "target"), binding, default);
    }

    [Theory]
    [InlineData("yes")]
    [InlineData("TrUe")]
    [InlineData("")]
    public void InvalidAppFolderBooleanCannotBeImportedOrTreatedAsDiskRoot(string setting)
    {
        var config = JsonSerializer.Serialize(new { yandex = new { type = "yandex", app_folder = setting } });
        Assert.Throws<IOException>(() => CloudConnections.ReadConnections(config));
    }

    [Fact]
    public async Task DifferentYandexApplicationRootWithSameUserCannotWriteAgainstReviewedBinding()
    {
        var reader = new SyntheticReader { AppFolder = "1", Account = "application-a" };
        var handler = new Handler((_, _) => throw new InvalidOperationException("Unexpected destination write."),
            _ => "same-user", access => access == "application-a" ? "root-a" : "root-b");
        var publisher = Publisher(handler, reader);
        var destination = new CloudConnection("yandex", "yandex", "");
        var binding = await publisher.GetAccountBindingAsync(destination, default);
        reader.Account = "application-b";
        var error = await Assert.ThrowsAsync<IOException>(() => publisher.EnsureDirectoryAsync(destination, new("yandex", "target"), binding, default));
        Assert.Contains("account or root changed", error.Message);
        Assert.All(handler.Requests, request => Assert.StartsWith("GET ", request));
    }

    [Fact]
    public async Task SourceRootChangeAfterRevalidationMustNotSendUnreviewedBytes()
    {
        var config = Path.Combine(_root, "synthetic.conf");
        File.WriteAllText(config, "");
        var reader = new ChangingSource();
        var connections = new CloudConnections(reader, config);
        var sent = new List<string>();
        var handler = new Handler(async (request, token) =>
        {
            var uri = request.RequestUri!;
            if (uri.AbsolutePath.EndsWith("/upload"))
                return Json("""{"href":"https://uploader.dst.yandex.net/upload-target/synthetic"}""");
            if (uri.Host == "uploader.dst.yandex.net")
            {
                sent.Add(await request.Content!.ReadAsStringAsync(token));
                return new HttpResponseMessage(HttpStatusCode.Created);
            }
            if (uri.AbsolutePath.EndsWith("/move")) return new HttpResponseMessage(HttpStatusCode.Created);
            if (request.Method == HttpMethod.Put)
            {
                // Simulate an external source-only config edit while creating the destination.
                reader.Root = "second-root";
                return new HttpResponseMessage(HttpStatusCode.Created);
            }
            return Json(JsonSerializer.Serialize(new { type = "file", size = 3, md5 = reader.CurrentHash }));
        });
        var publisher = new CloudPublisher(reader, connections, new HttpClient(handler));
        var engine = new RcloneTransferEngine(reader, connections, publisher);
        var plan = await engine.PlanAsync(new("rclone://source/", "rclone://yandex/target", 1, true));
        Assert.True(plan.CanStart);
        try { await engine.ExecutePlanAsync(plan); }
        catch (IOException) { /* A refusal is safe only if no wrong-root payload was sent. */ }
        Assert.Equal("second-root", reader.Root);
        Assert.DoesNotContain("BBB", sent);
        Assert.Empty(sent);
        Assert.Equal(0, reader.UnboundReads);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SourceSnapshotCannotBeRedirectedByConfigEditAfterIdentityValidation(bool changeAccount)
    {
        var config = Path.Combine(_root, "snapshot.conf");
        File.WriteAllText(config, "");
        var reader = new ChangingSource();
        var connections = new CloudConnections(reader, config);
        var sent = new List<string>();
        var handler = new Handler(async (request, token) =>
        {
            var uri = request.RequestUri!;
            if (uri.AbsolutePath.EndsWith("/upload"))
            {
                // Destination upload setup happens after the source snapshot was verified.
                // The source process must use the captured config, regardless of this edit.
                if (changeAccount) reader.SourceAccount = "different-account";
                else reader.Root = "second-root";
                return Json("""{"href":"https://uploader.dst.yandex.net/upload-target/synthetic"}""");
            }
            if (uri.Host == "uploader.dst.yandex.net")
            {
                sent.Add(await request.Content!.ReadAsStringAsync(token));
                return new HttpResponseMessage(HttpStatusCode.Created);
            }
            if (uri.AbsolutePath.EndsWith("/move")) return new HttpResponseMessage(HttpStatusCode.Created);
            if (request.Method == HttpMethod.Put) return new HttpResponseMessage(HttpStatusCode.Created);
            return Json(JsonSerializer.Serialize(new { type = "file", size = 3, md5 = ChangingSource.HashFor("first-root", "source-a") }));
        });
        var publisher = new CloudPublisher(reader, connections, new HttpClient(handler));
        var engine = new RcloneTransferEngine(reader, connections, publisher);
        var plan = await engine.PlanAsync(new("rclone://source/", "rclone://yandex/target", 1, true));
        Assert.True(plan.CanStart);
        Assert.NotNull(plan.SourceAccountBinding);
        // Verification will refuse to use the reconfigured account; the already authorized
        // payload must be exclusively from the original reviewed snapshot.
        await Assert.ThrowsAsync<IOException>(() => engine.ExecutePlanAsync(plan));
        Assert.Equal("AAA", Assert.Single(sent));
        Assert.Equal(0, reader.UnboundReads);
        Assert.Equal(1, reader.BoundReads);
    }

    private sealed class ChangingSource : IRcloneRunner
    {
        public string Root { get; set; } = "first-root";
        public string SourceAccount { get; set; } = "source-a";
        public int UnboundReads { get; private set; }
        public int BoundReads { get; private set; }
        private byte[] Bytes => BytesFor(Root, SourceAccount);
        public string CurrentHash => HashFor(Root, SourceAccount);
        private static byte[] BytesFor(string root, string account) => Encoding.UTF8.GetBytes(root == "first-root" && account == "source-a" ? "AAA" : "BBB");
        public static string HashFor(string root, string account) => Convert.ToHexString(MD5.HashData(BytesFor(root, account)));

        public Task<RcloneResponse> RunAsync(IReadOnlyList<string> args, CancellationToken token,
            string? input = null, Action<long>? transferred = null)
        {
            var oauth = JsonSerializer.Serialize(new { access_token = "synthetic" });
            string output = args[0] switch
            {
                "config" => JsonSerializer.Serialize(new
                {
                    source = new { type = "drive", scope = "drive.readonly", root_folder_id = Root, token = JsonSerializer.Serialize(new { access_token = SourceAccount, refresh_token = "unverified-refresh-token" }) },
                    yandex = new { type = "yandex", token = oauth }
                }),
                "about" => """{"free":100000}""",
                "lsjson" when args[1] == "source:" => JsonSerializer.Serialize(new[]
                {
                    new { Path = "file.txt", Size = 3, IsDir = false, ModTime = DateTime.UnixEpoch, Hashes = new { md5 = CurrentHash } }
                }),
                "lsjson" => "[]",
                _ => throw new InvalidOperationException()
            };
            return Task.FromResult(new RcloneResponse(0, output, RcloneFailure.None));
        }

        public async Task ReadFileAsync(RemoteLocation source, Func<Stream, CancellationToken, Task> consume,
            CancellationToken token)
        {
            UnboundReads++;
            using var stream = new MemoryStream(Bytes);
            await consume(stream, token);
        }

        public IRcloneRunner WithSnapshot(RcloneReadSnapshot snapshot) => new BoundReader(this, snapshot);

        private sealed class BoundReader(ChangingSource owner, RcloneReadSnapshot snapshot) : IRcloneRunner
        {
            private string Account
            {
                get
                {
                    using var oauth = JsonDocument.Parse(snapshot.Options["token"]);
                    Assert.False(oauth.RootElement.TryGetProperty("refresh_token", out _));
                    return oauth.RootElement.GetProperty("access_token").GetString()!;
                }
            }

            public IRcloneRunner WithSnapshot(RcloneReadSnapshot next) => throw new InvalidOperationException("Already bound.");

            public Task<RcloneResponse> RunAsync(IReadOnlyList<string> args, CancellationToken token,
                string? input = null, Action<long>? transferred = null)
            {
                Assert.StartsWith(snapshot.Name + ":", args[1]);
                var output = args[0] switch
                {
                    "about" => """{"free":100000}""",
                    "lsjson" when snapshot.Name == "source" => JsonSerializer.Serialize(new[]
                    {
                        new { Path = "file.txt", Size = 3, IsDir = false, ModTime = DateTime.UnixEpoch, Hashes = new { md5 = HashFor(snapshot.RootFolderId, Account) } }
                    }),
                    "lsjson" => "[]",
                    _ => throw new InvalidOperationException("Unexpected bound read.")
                };
                return Task.FromResult(new RcloneResponse(0, output, RcloneFailure.None));
            }

            public async Task ReadFileAsync(RemoteLocation source, Func<Stream, CancellationToken, Task> consume, CancellationToken token)
            {
                Assert.Equal(snapshot.Name, source.Name);
                owner.BoundReads++;
                using var stream = new MemoryStream(BytesFor(snapshot.RootFolderId, Account));
                await consume(stream, token);
            }
        }
    }

    public void Dispose() => Directory.Delete(_root, true);
}
