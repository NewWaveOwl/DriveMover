using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DriveMover.Application;
using DriveMover.Domain;
using DriveMover.Engines.Cloud;
using DriveMover.Engines.Native;
using DriveMover.Engines.Rclone;
using DriveMover.Infrastructure;

namespace DriveMover.Tests;

public sealed class NativeCloudTransportTests : IDisposable
{
    private readonly string _tempRoot = Directory.CreateDirectory(
        Path.Combine(Path.GetTempPath(), "DriveMover.NativeCloudTests", Guid.NewGuid().ToString("N"))).FullName;

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
                Directory.Delete(_tempRoot, recursive: true);
        }
        catch (IOException) { }
    }

    private static byte[] SyntheticPayload(int length, byte seed = 17)
    {
        var bytes = new byte[length];
        var state = (uint)(seed * 7919 + length);
        for (var i = 0; i < bytes.Length; i++)
        {
            state = state * 1664525u + 1013904223u;
            bytes[i] = (byte)(state >> 16);
        }
        return bytes;
    }

    [Fact]
    public void BoundedBufferPool_EnforcesHardLimit_TracksPeaks_AndReturnsAllBuffersToZero()
    {
        var pool = new BoundedBufferPool(hardLimitBytes: 512 * 1024);
        Assert.Equal(0, pool.CurrentRentedBytes);
        Assert.Same(PooledPayload.Empty, pool.Rent(0));

        var first = pool.Rent(256 * 1024);
        var second = pool.Rent(256 * 1024);
        Assert.Equal(512 * 1024, pool.CurrentRentedBytes);
        Assert.Equal(512 * 1024, pool.PeakRentedBytes);
        Assert.Equal(2, pool.CurrentRentedBuffers);
        Assert.Equal(2, pool.PeakRentedBuffers);

        Assert.Throws<InvalidOperationException>(() => pool.Rent(1));

        first.Dispose();
        first.Dispose(); // Idempotent disposal must not double-decrement accounting.
        Assert.Equal(256 * 1024, pool.CurrentRentedBytes);
        Assert.Equal(1, pool.CurrentRentedBuffers);
        Assert.Throws<ObjectDisposedException>(() => _ = first.Memory);

        second.Dispose();
        Assert.Equal(0, pool.CurrentRentedBytes);
        Assert.Equal(0, pool.CurrentRentedBuffers);
        Assert.Equal(512 * 1024, pool.PeakRentedBytes);
        Assert.Equal(2, pool.PeakRentedBuffers);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MultiChunkResumableUpload_GoogleDrive_Handles308PartialAckAndSessionRecovery_WithinBoundedMemory(bool doubleBuffered)
    {
        using var server = new MockCloudHttpServer();
        using var http = server.CreateHttpClient();

        // 1.5 MiB payload with 512 KiB chunks -> 3 resumable chunks (each 2 * 256 KiB aligned).
        var largeBytes = SyntheticPayload(1536 * 1024, seed: 3);
        var smallA = SyntheticPayload(32 * 1024, seed: 4);
        var smallB = SyntheticPayload(48 * 1024, seed: 5);
        var modified = new DateTime(2026, 3, 15, 10, 30, 0, DateTimeKind.Utc);

        server.Yandex.AddDirectory("src");
        server.Yandex.AddDirectory("src/nested");
        server.Yandex.AddFile("src/large.bin", largeBytes, modified);
        server.Yandex.AddFile("src/nested/small-a.bin", smallA, modified);
        server.Yandex.AddFile("src/nested/small-b.bin", smallB, modified);
        server.Yandex.AddFile("src/empty.bin", [], modified);

        // Simulate:
        // 1) First resumable chunk PUT only commits the first 256 KiB (HTTP 308 Range: bytes=0-262143).
        // 2) Second resumable chunk PUT commits 256 KiB on the server and then fails with HTTP 503,
        //    forcing a `Content-Range: bytes */total` 308 status query and resume from exact server offset.
        server.GooglePartialAckFirstResumableChunkBytes = 256 * 1024;
        server.GoogleDropAfterPartialCommitOnChunkIndex = 2;

        var budgetBytes = (doubleBuffered ? 2 : 1) * 1024 * 1024L;
        var pool = new BoundedBufferPool(budgetBytes);
        var auth = server.CreateAuthSource(http);
        var transport = new NativeCloudTransport(
            auth,
            [new GoogleDriveNativeAdapter(http), new YandexDiskNativeAdapter(http)],
            pool,
            chunkSizeBytesOverride: 512 * 1024);
        var engine = new NativeCloudTransferEngine(transport);

        var request = new MigrationRequest(
            "cloud://yd/src",
            "cloud://gd/dst",
            BufferMiB: 1,
            ZeroLocalFileCopies: true,
            Engine: EnginePreference.Automatic,
            ParallelTransfers: 1,
            MemoryBudgetMiB: doubleBuffered ? 2 : 1);

        Assert.Equal(doubleBuffered, MigrationRouter.UsesDoubleBuffering(request));

        var plan = await engine.PlanAsync(request);
        Assert.True(plan.CanStart);
        Assert.Equal(4, plan.Files.Count);

        var progressEvents = new List<MigrationProgress>();
        var result = await engine.ExecutePlanAsync(plan, new SynchronousProgress(progressEvents.Add));

        Assert.True(result.ProviderVerified);
        Assert.Equal(4, result.FilesVerified);
        Assert.Equal(largeBytes.Length + smallA.Length + smallB.Length, result.BytesVerified);
        Assert.Empty(result.VerificationIssues!);

        Assert.True(server.GoogleResumableStatusQueries >= 1);
        Assert.Equal(largeBytes, server.Google.GetFileBytes("dst/large.bin"));
        Assert.Equal(smallA, server.Google.GetFileBytes("dst/nested/small-a.bin"));
        Assert.Equal(smallB, server.Google.GetFileBytes("dst/nested/small-b.bin"));
        Assert.Empty(server.Google.GetFileBytes("dst/empty.bin"));

        // Memory budget strictly honored and all pooled buffers returned.
        Assert.Equal(0, pool.CurrentRentedBytes);
        Assert.Equal(0, pool.CurrentRentedBuffers);
        Assert.True(pool.PeakRentedBytes <= budgetBytes, $"Peak rented {pool.PeakRentedBytes} exceeded budget {budgetBytes}.");
        Assert.Contains(progressEvents, p => p.Phase == MigrationPhase.Retrying && p.RetryCount >= 1);
    }

    [Fact]
    public async Task Http429RetryAfter_PacesTransferLimits_HalvesAutoConcurrency_AndCompletesVerified()
    {
        using var server = new MockCloudHttpServer();
        using var http = server.CreateHttpClient();

        var modified = new DateTime(2026, 2, 10, 8, 0, 0, DateTimeKind.Utc);
        server.Google.AddDirectory("src");
        for (var i = 0; i < 4; i++)
            server.Google.AddFile($"src/file-{i}.bin", SyntheticPayload(96 * 1024, (byte)(10 + i)), modified);

        var injected429 = 0;
        server.FaultInjector = (req, _) =>
        {
            if (req.RequestUri!.AbsolutePath.EndsWith("/resources/upload", StringComparison.Ordinal) &&
                Interlocked.Increment(ref injected429) == 1)
            {
                var throttled = new HttpResponseMessage(HttpStatusCode.TooManyRequests)
                {
                    Content = new StringContent("""{"error":"TooManyRequestsError"}""", Encoding.UTF8, "application/json")
                };
                throttled.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromMilliseconds(120));
                return throttled;
            }
            return null;
        };

        var pool = new BoundedBufferPool(16 * 1024 * 1024);
        var auth = server.CreateAuthSource(http);
        var engine = new NativeCloudTransferEngine(
            auth,
            [new GoogleDriveNativeAdapter(http), new YandexDiskNativeAdapter(http)],
            pool);

        var request = new MigrationRequest(
            "cloud://gd/src",
            "cloud://yd/dst",
            BufferMiB: 2,
            ZeroLocalFileCopies: true,
            ParallelTransfers: 4,
            MemoryBudgetMiB: 16,
            ApiRequestsPerSecond: 50);

        var plan = await engine.PlanAsync(request);
        Assert.True(plan.CanStart);

        var tuning = new TransferTuning(plan.Request);
        Assert.Equal(4, tuning.Status.CurrentParallel);

        var snapshots = new List<MigrationProgress>();
        MigrationResult result;
        using (tuning.Attach())
        {
            result = await engine.ExecutePlanAsync(plan, new SynchronousProgress(snapshots.Add));
        }

        Assert.True(result.ProviderVerified);
        Assert.Equal(4, result.FilesVerified);
        Assert.Empty(result.VerificationIssues!);
        Assert.Equal(2, tuning.Status.CurrentParallel); // Halved from 4 -> 2 on 429 feedback (only 4 files < 8 recovery threshold).
        Assert.Contains(snapshots, s => s.ThrottleWaits > 0);
        Assert.Equal(0, pool.CurrentRentedBytes);
    }

    [Fact]
    public async Task Http401TokenRefresh_RotatesSameAccountToken_AndRejectsMidTransferAccountSwap()
    {
        using var server = new MockCloudHttpServer();
        using var http = server.CreateHttpClient();

        var modified = new DateTime(2026, 4, 1, 12, 0, 0, DateTimeKind.Utc);
        var payload = SyntheticPayload(128 * 1024, seed: 21);
        server.Yandex.AddDirectory("src");
        server.Yandex.AddFile("src/doc.bin", payload, modified);

        var auth = server.CreateAuthSource(http);
        var engine = new NativeCloudTransferEngine(
            auth,
            [new GoogleDriveNativeAdapter(http), new YandexDiskNativeAdapter(http)]);

        var request = new MigrationRequest("cloud://yd/src", "cloud://gd/dst", BufferMiB: 1, ZeroLocalFileCopies: true);
        var plan = await engine.PlanAsync(request);
        Assert.True(plan.CanStart);

        // 1. Expire both active access tokens mid-flight (same underlying Google permissionId & Yandex UID).
        server.RotateRequiredAccessTokens();
        var result = await engine.ExecutePlanAsync(plan);
        Assert.True(result.ProviderVerified);
        Assert.Equal(1, result.FilesVerified);
        Assert.True(server.GoogleRefreshCount >= 1);
        Assert.True(server.YandexRefreshCount >= 1);
        Assert.Equal(payload, server.Google.GetFileBytes("dst/doc.bin"));

        // 2. Now simulate an account swap behind the refresh token:
        // Review a new plan for dst2, then rotate Google's refresh outcome to a DIFFERENT account permissionId!
        var secondPlan = await engine.PlanAsync(request with { DestinationPath = "cloud://gd/dst-swapped" });
        server.GoogleAccountPermissionId = "swapped-attacker-permission-id";
        server.ExpireGoogleTokenOnly();

        var ex = await Assert.ThrowsAsync<IOException>(() => engine.ExecutePlanAsync(secondPlan));
        Assert.Contains("account or root changed since review", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.False(server.Google.Exists("dst-swapped/doc.bin"));
    }

    [Fact]
    public async Task SourceAndDestinationHashTamper_AbortsBeforeCommit_AndNeverPublishesCorruptData()
    {
        // Case A: Source bytes tampered after plan review during Google resumable upload -> session aborted with DELETE.
        using (var server = new MockCloudHttpServer())
        using (var http = server.CreateHttpClient())
        {
            var modified = new DateTime(2026, 4, 2, 9, 0, 0, DateTimeKind.Utc);
            var original = SyntheticPayload(768 * 1024, seed: 31);
            server.Yandex.AddDirectory("src");
            server.Yandex.AddFile("src/ archive.bin".Replace(" ", "", StringComparison.Ordinal), original, modified);

            var pool = new BoundedBufferPool(4 * 1024 * 1024);
            var transport = new NativeCloudTransport(
                server.CreateAuthSource(http),
                [new GoogleDriveNativeAdapter(http), new YandexDiskNativeAdapter(http)],
                pool,
                chunkSizeBytesOverride: 256 * 1024);
            var engine = new NativeCloudTransferEngine(transport);

            var plan = await engine.PlanAsync(new MigrationRequest("cloud://yd/src", "cloud://gd/dst", BufferMiB: 1, ZeroLocalFileCopies: true));
            server.TamperYandexDownloadBytes = true;

            var tamperEx = await Assert.ThrowsAsync<CloudTransportException>(() => engine.ExecutePlanAsync(plan));
            Assert.Equal(CloudFailureKind.Integrity, tamperEx.Failure);
            Assert.True(server.GoogleAbortedUploadSessions >= 1);
            Assert.False(server.Google.Exists("dst/archive.bin"));
            Assert.Equal(0, pool.CurrentRentedBytes);
        }

        // Case B: Source bytes tampered during Yandex staged upload -> .partial deleted permanently, final file never created.
        using (var server = new MockCloudHttpServer())
        using (var http = server.CreateHttpClient())
        {
            var modified = new DateTime(2026, 4, 2, 9, 0, 0, DateTimeKind.Utc);
            server.Google.AddDirectory("src");
            server.Google.AddFile("src/payload.bin", SyntheticPayload(600 * 1024, seed: 32), modified);

            var pool = new BoundedBufferPool(4 * 1024 * 1024);
            var transport = new NativeCloudTransport(
                server.CreateAuthSource(http),
                [new GoogleDriveNativeAdapter(http), new YandexDiskNativeAdapter(http)],
                pool,
                chunkSizeBytesOverride: 256 * 1024);
            var engine = new NativeCloudTransferEngine(transport);

            var plan = await engine.PlanAsync(new MigrationRequest("cloud://gd/src", "cloud://yd/dst", BufferMiB: 1, ZeroLocalFileCopies: true));
            server.TamperGoogleDownloadBytes = true;

            var tamperEx = await Assert.ThrowsAsync<CloudTransportException>(() => engine.ExecutePlanAsync(plan));
            Assert.Equal(CloudFailureKind.Integrity, tamperEx.Failure);
            Assert.True(server.YandexDeletedStages >= 1);
            Assert.False(server.Yandex.Exists("dst/payload.bin"));
            Assert.Equal(0, pool.CurrentRentedBytes);
        }

        // Case C: Destination provider returns corrupted committed checksum -> VerifyCommitted rejects immediately.
        using (var server = new MockCloudHttpServer())
        using (var http = server.CreateHttpClient())
        {
            var modified = new DateTime(2026, 4, 2, 9, 0, 0, DateTimeKind.Utc);
            server.Yandex.AddDirectory("src");
            server.Yandex.AddFile("src/check.bin", SyntheticPayload(300 * 1024, seed: 33), modified);

            var engine = new NativeCloudTransferEngine(
                new NativeCloudTransport(
                    server.CreateAuthSource(http),
                    [new GoogleDriveNativeAdapter(http), new YandexDiskNativeAdapter(http)],
                    chunkSizeBytesOverride: 256 * 1024));

            var plan = await engine.PlanAsync(new MigrationRequest("cloud://yd/src", "cloud://gd/dst", BufferMiB: 1, ZeroLocalFileCopies: true));
            server.TamperGoogleCommittedHash = true;

            var destTamperEx = await Assert.ThrowsAsync<CloudTransportException>(() => engine.ExecutePlanAsync(plan));
            Assert.Equal(CloudFailureKind.Integrity, destTamperEx.Failure);
        }
    }

    [Fact]
    public async Task DuplicateRemoteNames_AndGoogleDocsNativeItems_BlockMigrationSafely()
    {
        using var server = new MockCloudHttpServer();
        using var http = server.CreateHttpClient();
        var modified = new DateTime(2026, 3, 20, 14, 0, 0, DateTimeKind.Utc);

        // 1. Google Docs native items produce blocking PlanIssue even when Min/Max size filters are active.
        server.Google.AddDirectory("docs-src");
        server.Google.AddFile("docs-src/normal.bin", SyntheticPayload(2048, seed: 41), modified);
        server.Google.AddNativeDocument("docs-src/budget-sheet", "application/vnd.google-apps.spreadsheet", modified);

        var engine = new NativeCloudTransferEngine(
            server.CreateAuthSource(http),
            [new GoogleDriveNativeAdapter(http), new YandexDiskNativeAdapter(http)]);

        var docPlan = await engine.PlanAsync(new MigrationRequest(
            "cloud://gd/docs-src",
            "cloud://yd/docs-dst",
            BufferMiB: 1,
            ZeroLocalFileCopies: true,
            Filter: new MigrationFilter(MinimumBytes: 100, MaximumBytes: 10_000)));

        Assert.False(docPlan.CanStart);
        Assert.Contains(docPlan.Issues, issue =>
            issue.IsBlocking &&
            issue.Path == "budget-sheet" &&
            issue.Message.Contains("Provider-native document", StringComparison.Ordinal));

        // 2. Duplicate sibling names in Google Drive throw DuplicateCloudPathException on PlanAsync.
        server.Google.AddDirectory("dup-src");
        server.Google.AddFile("dup-src/report.pdf", SyntheticPayload(1024, seed: 42), modified, allowDuplicateSibling: true);
        server.Google.AddFile("dup-src/report.pdf", SyntheticPayload(2048, seed: 43), modified, allowDuplicateSibling: true);

        await Assert.ThrowsAsync<DuplicateCloudPathException>(() =>
            engine.PlanAsync(new MigrationRequest("cloud://gd/dup-src", "cloud://yd/dup-dst", BufferMiB: 1, ZeroLocalFileCopies: true)));
    }

    [Fact]
    public async Task InterruptedMigrationRetry_SkipsAlreadyCommittedIdenticalFiles_WithoutReuploading()
    {
        using var server = new MockCloudHttpServer();
        using var http = server.CreateHttpClient();
        var modified = new DateTime(2026, 3, 25, 16, 0, 0, DateTimeKind.Utc);

        var file1 = SyntheticPayload(300 * 1024, seed: 51);
        var file2 = SyntheticPayload(320 * 1024, seed: 52);
        var file3 = SyntheticPayload(340 * 1024, seed: 53);

        server.Yandex.AddDirectory("src");
        server.Yandex.AddFile("src/01-first.bin", file1, modified);
        server.Yandex.AddFile("src/02-second.bin", file2, modified);
        server.Yandex.AddFile("src/03-third.bin", file3, modified);

        var transport = new NativeCloudTransport(
            server.CreateAuthSource(http),
            [new GoogleDriveNativeAdapter(http), new YandexDiskNativeAdapter(http)],
            chunkSizeBytesOverride: 256 * 1024);
        var engine = new NativeCloudTransferEngine(transport);

        var request = new MigrationRequest(
            "cloud://yd/src",
            "cloud://gd/dst",
            BufferMiB: 1,
            ZeroLocalFileCopies: true,
            ParallelTransfers: 1,
            MemoryBudgetMiB: 1);

        var plan = await engine.PlanAsync(request);
        Assert.True(plan.CanStart);
        Assert.Equal(3, plan.Files.Count);

        // Cancel immediately after 01-first.bin finishes committing, when 02-second.bin starts uploading.
        using var cts = new CancellationTokenSource();
        server.FaultInjector = (req, _) =>
        {
            if (server.Google.Exists("dst/01-first.bin") &&
                req.Method == HttpMethod.Post &&
                req.RequestUri!.AbsolutePath.Contains("/upload/drive/v3/files", StringComparison.Ordinal))
            {
                cts.Cancel();
            }
            return null;
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => engine.ExecutePlanAsync(plan, cancellationToken: cts.Token));
        Assert.True(server.Google.Exists("dst/01-first.bin"));
        Assert.False(server.Google.Exists("dst/03-third.bin"));

        // Clear fault hook and reset download counters; retry with the exact same reviewed plan.
        server.FaultInjector = null;
        var downloadsBeforeRetry = server.YandexDownloadCount("src/01-first.bin");

        var retryResult = await engine.ExecutePlanAsync(plan);
        Assert.True(retryResult.ProviderVerified);
        Assert.Equal(3, retryResult.FilesVerified);
        Assert.Equal(file1.Length + file2.Length + file3.Length, retryResult.BytesVerified);
        Assert.Equal(file2.Length + file3.Length, retryResult.BytesCopied);
        Assert.Empty(retryResult.VerificationIssues!);

        // Confirmed file 01-first.bin was identified as Identical during revalidation and never re-downloaded.
        Assert.Equal(downloadsBeforeRetry, server.YandexDownloadCount("src/01-first.bin"));
        Assert.Equal(file1, server.Google.GetFileBytes("dst/01-first.bin"));
        Assert.Equal(file2, server.Google.GetFileBytes("dst/02-second.bin"));
        Assert.Equal(file3, server.Google.GetFileBytes("dst/03-third.bin"));
    }

    [Fact]
    public async Task RcloneParity_BothDirections_ProduceIdenticalPlansIssuesAndVerifiedResults()
    {
        var modified = new DateTime(2026, 3, 28, 11, 45, 0, DateTimeKind.Utc);
        var identicalBytes = SyntheticPayload(12 * 1024, seed: 61);
        var smallBytes = SyntheticPayload(64 * 1024, seed: 62);
        var multiChunkBytes = SyntheticPayload(1280 * 1024, seed: 63);
        var conflictingDestBytes = SyntheticPayload(12 * 1024, seed: 99);

        // 1. Blocked Plan Parity (conflicts + native Google Docs + excluded entries) in Google -> Yandex direction.
        using (var blockedServer = new MockCloudHttpServer())
        using (var blockedHttp = blockedServer.CreateHttpClient())
        {
            blockedServer.Google.AddDirectory("gsrc");
            blockedServer.Google.AddFile("gsrc/same.bin", identicalBytes, modified);
            blockedServer.Google.AddFile("gsrc/conflict.bin", identicalBytes, modified);
            blockedServer.Google.AddFile("gsrc/skip.tmp", smallBytes, modified);
            blockedServer.Google.AddNativeDocument("gsrc/notes", "application/vnd.google-apps.document", modified);

            blockedServer.Yandex.AddDirectory("ydst");
            blockedServer.Yandex.AddFile("ydst/same.bin", identicalBytes, modified);
            blockedServer.Yandex.AddFile("ydst/conflict.bin", conflictingDestBytes, modified);

            var (rcloneBlocked, nativeBlocked) = CreateParityEngines(blockedServer, blockedHttp, Path.Combine(_tempRoot, "parity-blocked"));
            var filter = new MigrationFilter(Exclude: "*.tmp");
            var req = new MigrationRequest("rclone://gd/gsrc", "rclone://yd/ydst", BufferMiB: 1, ZeroLocalFileCopies: true, Filter: filter);

            var rclonePlan = await rcloneBlocked.PlanAsync(req);
            var nativePlan = await nativeBlocked.PlanAsync(req with { Engine = EnginePreference.DirectCloud });

            AssertPlansEquivalent(rclonePlan, nativePlan);
            Assert.False(nativePlan.CanStart);
        }

        // 2. Full Execution + Verification Parity: Yandex Disk -> Google Drive.
        void SeedYandexToGoogle(MockCloudHttpServer s)
        {
            s.Yandex.AddDirectory("ysrc");
            s.Yandex.AddDirectory("ysrc/empty-dir");
            s.Yandex.AddDirectory("ysrc/sub");
            s.Yandex.AddFile("ysrc/already.bin", identicalBytes, modified);
            s.Yandex.AddFile("ysrc/zero.bin", [], modified);
            s.Yandex.AddFile("ysrc/sub/small.bin", smallBytes, modified);
            s.Yandex.AddFile("ysrc/sub/large.bin", multiChunkBytes, modified);
            s.Yandex.AddFile("ysrc/ignored.bak", smallBytes, modified);

            s.Google.AddDirectory("gdst");
            s.Google.AddFile("gdst/already.bin", identicalBytes, modified);
            s.Google.AddFile("gdst/unrelated-preserved.txt", Encoding.UTF8.GetBytes("keep me"), modified);
        }

        await AssertFullExecutionParityAsync(
            SeedYandexToGoogle,
            new MigrationRequest(
                "rclone://yd/ysrc",
                "rclone://gd/gdst",
                BufferMiB: 1,
                ZeroLocalFileCopies: true,
                Filter: new MigrationFilter(Exclude: "*.bak"),
                ParallelTransfers: 2,
                MemoryBudgetMiB: 4),
            verifyServerState: s =>
            {
                Assert.Equal(identicalBytes, s.Google.GetFileBytes("gdst/already.bin"));
                Assert.Empty(s.Google.GetFileBytes("gdst/zero.bin"));
                Assert.Equal(smallBytes, s.Google.GetFileBytes("gdst/sub/small.bin"));
                Assert.Equal(multiChunkBytes, s.Google.GetFileBytes("gdst/sub/large.bin"));
                Assert.Equal("keep me", Encoding.UTF8.GetString(s.Google.GetFileBytes("gdst/unrelated-preserved.txt")));
                Assert.True(s.Google.DirectoryExists("gdst/empty-dir"));
            },
            label: "yd-to-gd");

        // 3. Full Execution + Verification Parity: Google Drive -> Yandex Disk.
        void SeedGoogleToYandex(MockCloudHttpServer s)
        {
            s.Google.AddDirectory("gsrc");
            s.Google.AddDirectory("gsrc/empty-dir");
            s.Google.AddDirectory("gsrc/sub");
            s.Google.AddFile("gsrc/already.bin", identicalBytes, modified);
            s.Google.AddFile("gsrc/zero.bin", [], modified);
            s.Google.AddFile("gsrc/sub/small.bin", smallBytes, modified);
            s.Google.AddFile("gsrc/sub/large.bin", multiChunkBytes, modified);
            s.Google.AddFile("gsrc/ignored.bak", smallBytes, modified);

            s.Yandex.AddDirectory("ydst");
            s.Yandex.AddFile("ydst/already.bin", identicalBytes, modified);
            s.Yandex.AddFile("ydst/unrelated-preserved.txt", Encoding.UTF8.GetBytes("keep me"), modified);
        }

        await AssertFullExecutionParityAsync(
            SeedGoogleToYandex,
            new MigrationRequest(
                "rclone://gd/gsrc",
                "rclone://yd/ydst",
                BufferMiB: 1,
                ZeroLocalFileCopies: true,
                Filter: new MigrationFilter(Exclude: "*.bak"),
                ParallelTransfers: 2,
                MemoryBudgetMiB: 4),
            verifyServerState: s =>
            {
                Assert.Equal(identicalBytes, s.Yandex.GetFileBytes("ydst/already.bin"));
                Assert.Empty(s.Yandex.GetFileBytes("ydst/zero.bin"));
                Assert.Equal(smallBytes, s.Yandex.GetFileBytes("ydst/sub/small.bin"));
                Assert.Equal(multiChunkBytes, s.Yandex.GetFileBytes("ydst/sub/large.bin"));
                Assert.Equal("keep me", Encoding.UTF8.GetString(s.Yandex.GetFileBytes("ydst/unrelated-preserved.txt")));
                Assert.True(s.Yandex.DirectoryExists("ydst/empty-dir"));
            },
            label: "gd-to-yd");
    }

    [Fact]
    public async Task CloudConnectionsAuthBridge_ExecutesCloudAndRcloneSchemes_WithZeroRcloneProcesses()
    {
        using var server = new MockCloudHttpServer();
        using var http = server.CreateHttpClient();
        var modified = new DateTime(2026, 4, 5, 7, 15, 0, DateTimeKind.Utc);
        var payload = SyntheticPayload(192 * 1024, seed: 77);

        server.Yandex.AddDirectory("src");
        server.Yandex.AddFile("src/item.bin", payload, modified);

        var configPath = Path.Combine(_tempRoot, "dedicated-rclone.conf");
        var expiry = DateTimeOffset.UtcNow.AddHours(1).ToString("O", CultureInfo.InvariantCulture);
        await File.WriteAllTextAsync(configPath, $"""
            # Dedicated synthetic DriveMover config
            [yd]
            type = yandex
            app_folder = false
            client_id = synthetic-yd-client
            client_secret = synthetic-yd-secret
            token = {JsonSerializer.Serialize(new { access_token = server.YandexAccessToken, token_type = "OAuth", refresh_token = server.YandexRefreshToken, expiry })}

            [gd]
            type = drive
            scope = drive.file
            client_id = synthetic-gd-client
            client_secret = synthetic-gd-secret
            token = {JsonSerializer.Serialize(new { access_token = server.GoogleAccessToken, token_type = "Bearer", refresh_token = server.GoogleRefreshToken, expiry })}
            """);

        var zeroProcessRunner = new ThrowingRcloneRunner();
        var connections = new CloudConnections(zeroProcessRunner, configPath);
        var bridge = new CloudConnectionsAuthBridge(
            connections,
            new NativeCloudAuthSource(
                httpClient: http,
                googleTokenEndpoint: new Uri("https://oauth2.googleapis.com/token"),
                yandexTokenEndpoint: new Uri("https://oauth.yandex.com/token")));

        var directEngine = new NativeCloudTransferEngine(
            bridge,
            [new GoogleDriveNativeAdapter(http), new YandexDiskNativeAdapter(http)]);
        var router = new MigrationRouter([new NativeTransferEngine(), directEngine]);

        // 1. Automatic routing with cloud:// scheme selects DirectCloud and spawns 0 Rclone processes.
        var cloudRequest = new MigrationRequest("cloud://yd/src", "cloud://gd/dst-cloud", BufferMiB: 1, ZeroLocalFileCopies: true);
        Assert.Equal(EnginePreference.DirectCloud, router.Select(cloudRequest).Kind);
        var cloudResult = await router.CopyAsync(cloudRequest);
        Assert.True(cloudResult.ProviderVerified);
        Assert.Equal(1, cloudResult.FilesVerified);
        Assert.Equal(payload, server.Google.GetFileBytes("dst-cloud/item.bin"));

        // 2. Explicit DirectCloud routing with existing rclone:// scheme also spawns 0 Rclone processes.
        var rcloneSchemeRequest = new MigrationRequest(
            "rclone://yd/src",
            "rclone://gd/dst-rclone-scheme",
            BufferMiB: 1,
            ZeroLocalFileCopies: true,
            Engine: EnginePreference.DirectCloud);
        Assert.Equal(EnginePreference.DirectCloud, router.Select(rcloneSchemeRequest).Kind);
        var rcloneSchemeResult = await router.CopyAsync(rcloneSchemeRequest);
        Assert.True(rcloneSchemeResult.ProviderVerified);
        Assert.Equal(1, rcloneSchemeResult.FilesVerified);
        Assert.Equal(payload, server.Google.GetFileBytes("dst-rclone-scheme/item.bin"));
        Assert.Equal(0, zeroProcessRunner.Calls);
    }

    private async Task AssertFullExecutionParityAsync(
        Action<MockCloudHttpServer> seed,
        MigrationRequest rcloneRequest,
        Action<MockCloudHttpServer> verifyServerState,
        string label)
    {
        using var rcloneServer = new MockCloudHttpServer();
        using var rcloneHttp = rcloneServer.CreateHttpClient();
        seed(rcloneServer);

        using var nativeServer = new MockCloudHttpServer();
        using var nativeHttp = nativeServer.CreateHttpClient();
        seed(nativeServer);

        var (rcloneEngine, _) = CreateParityEngines(rcloneServer, rcloneHttp, Path.Combine(_tempRoot, label + "-rclone"));
        var (_, nativeEngine) = CreateParityEngines(nativeServer, nativeHttp, Path.Combine(_tempRoot, label + "-native"));

        var rclonePlan = await rcloneEngine.PlanAsync(rcloneRequest);
        var nativePlan = await nativeEngine.PlanAsync(rcloneRequest with { Engine = EnginePreference.DirectCloud });

        AssertPlansEquivalent(rclonePlan, nativePlan);
        Assert.True(rclonePlan.CanStart);
        Assert.True(nativePlan.CanStart);

        var rcloneResult = await rcloneEngine.ExecutePlanAsync(rclonePlan);
        var nativeResult = await nativeEngine.ExecutePlanAsync(nativePlan);

        Assert.Equal(rcloneResult.ProviderVerified, nativeResult.ProviderVerified);
        Assert.Equal(rcloneResult.FilesVerified, nativeResult.FilesVerified);
        Assert.Equal(rcloneResult.BytesVerified, nativeResult.BytesVerified);
        Assert.Equal(rcloneResult.BytesCopied, nativeResult.BytesCopied);
        Assert.Equal(rcloneResult.VerificationIssues!, nativeResult.VerificationIssues!);

        verifyServerState(rcloneServer);
        verifyServerState(nativeServer);
    }

    private static void AssertPlansEquivalent(MigrationPlan rclonePlan, MigrationPlan nativePlan)
    {
        Assert.Equal(rclonePlan.CanStart, nativePlan.CanStart);
        Assert.Equal(rclonePlan.SourceAccountBinding, nativePlan.SourceAccountBinding);
        Assert.Equal(rclonePlan.DestinationAccountBinding, nativePlan.DestinationAccountBinding);
        Assert.Equal(rclonePlan.SkippedEntries, nativePlan.SkippedEntries);
        Assert.Equal(rclonePlan.AvailableBytes, nativePlan.AvailableBytes);
        Assert.Equal(rclonePlan.EffectiveParallelTransfers, nativePlan.EffectiveParallelTransfers);
        Assert.Equal(rclonePlan.SourceListingEntries, nativePlan.SourceListingEntries);
        Assert.Equal(rclonePlan.DestinationListingEntries, nativePlan.DestinationListingEntries);
        Assert.Equal(rclonePlan.ProjectedDestinationListingEntries, nativePlan.ProjectedDestinationListingEntries);
        Assert.Equal(rclonePlan.DestinationDirectories, nativePlan.DestinationDirectories);
        Assert.Equal(rclonePlan.Issues, nativePlan.Issues);
        Assert.Equal(rclonePlan.Files.Count, nativePlan.Files.Count);

        for (var i = 0; i < rclonePlan.Files.Count; i++)
        {
            var r = rclonePlan.Files[i];
            var n = nativePlan.Files[i];
            Assert.Equal(r.RelativePath, n.RelativePath);
            Assert.Equal(r.SourcePath, n.SourcePath);
            Assert.Equal(r.DestinationPath, n.DestinationPath);
            Assert.Equal(r.Length, n.Length);
            Assert.Equal(r.ModifiedUtc, n.ModifiedUtc);
            Assert.Equal(r.Disposition, n.Disposition);
            Assert.Equal(r.DestinationHash, n.DestinationHash);
        }
    }

    private static (RcloneTransferEngine Rclone, NativeCloudTransferEngine Native) CreateParityEngines(
        MockCloudHttpServer server,
        HttpClient http,
        string dir)
    {
        Directory.CreateDirectory(dir);
        var configPath = Path.Combine(dir, "parity.conf");
        File.WriteAllText(configPath, "");

        var runner = new MirrorRcloneRunner(server);
        var connections = new CloudConnections(runner, configPath);
        var publisher = new CloudPublisher(runner, connections, transport: http);
        var rcloneEngine = new RcloneTransferEngine(runner, connections, publisher);

        var nativeEngine = new NativeCloudTransferEngine(
            server.CreateAuthSource(http),
            [new GoogleDriveNativeAdapter(http), new YandexDiskNativeAdapter(http)]);

        return (rcloneEngine, nativeEngine);
    }

    private sealed class SynchronousProgress(Action<MigrationProgress> callback) : IProgress<MigrationProgress>
    {
        public void Report(MigrationProgress value) => callback(value);
    }

    private sealed class ThrowingRcloneRunner : IRcloneRunner
    {
        private int _calls;
        public int Calls => Volatile.Read(ref _calls);

        public IRcloneRunner WithSnapshot(RcloneReadSnapshot snapshot)
        {
            Interlocked.Increment(ref _calls);
            throw new InvalidOperationException("Rclone process runner must not be invoked by DirectCloud.");
        }

        public Task<RcloneResponse> RunAsync(IReadOnlyList<string> args, CancellationToken token, string? input = null, Action<long>? transferred = null)
        {
            Interlocked.Increment(ref _calls);
            throw new InvalidOperationException($"Unexpected Rclone command: {string.Join(' ', args)}");
        }

        public Task ReadFileAsync(RemoteLocation source, Func<Stream, CancellationToken, Task> consume, CancellationToken token)
        {
            Interlocked.Increment(ref _calls);
            throw new InvalidOperationException("Unexpected Rclone file read.");
        }
    }

    /// <summary>
    /// Adapter allowing RcloneTransferEngine to read listings, quota, and cat streams from
    /// the exact same MockCloudHttpServer state while CloudPublisher performs real HTTP publication.
    /// </summary>
    private sealed class MirrorRcloneRunner(MockCloudHttpServer server) : IRcloneRunner
    {
        public IRcloneRunner WithSnapshot(RcloneReadSnapshot snapshot) => this;

        public Task<RcloneResponse> RunAsync(
            IReadOnlyList<string> args,
            CancellationToken token,
            string? input = null,
            Action<long>? transferred = null)
        {
            if (args is ["config", "dump"])
            {
                var expiry = DateTimeOffset.UtcNow.AddHours(1).ToString("O", CultureInfo.InvariantCulture);
                var json = JsonSerializer.Serialize(new Dictionary<string, object>
                {
                    ["gd"] = new Dictionary<string, string>
                    {
                        ["type"] = "drive",
                        ["scope"] = "drive.file",
                        ["client_id"] = "synthetic-gd-client",
                        ["client_secret"] = "synthetic-gd-secret",
                        ["token"] = JsonSerializer.Serialize(new
                        {
                            access_token = server.GoogleAccessToken,
                            token_type = "Bearer",
                            refresh_token = server.GoogleRefreshToken,
                            expiry
                        })
                    },
                    ["yd"] = new Dictionary<string, string>
                    {
                        ["type"] = "yandex",
                        ["app_folder"] = "false",
                        ["client_id"] = "synthetic-yd-client",
                        ["client_secret"] = "synthetic-yd-secret",
                        ["token"] = JsonSerializer.Serialize(new
                        {
                            access_token = server.YandexAccessToken,
                            token_type = "OAuth",
                            refresh_token = server.YandexRefreshToken,
                            expiry
                        })
                    }
                });
                return Task.FromResult(new RcloneResponse(0, json, RcloneFailure.None));
            }

            if (args is ["about", var target, "--json"])
            {
                var name = target.Split(':', 2)[0];
                var free = name == "gd"
                    ? server.GoogleQuotaLimit - server.GoogleUsedBytes
                    : server.YandexTotalBytes - server.YandexUsedBytes;
                var json = JsonSerializer.Serialize(new { free });
                return Task.FromResult(new RcloneResponse(0, json, RcloneFailure.None));
            }

            if (args is ["lsjson", var remoteArg, "--recursive", "--hash"])
            {
                var split = remoteArg.Split(':', 2);
                var remoteName = split[0];
                var rootFolder = split[1].Trim('/');
                if (remoteName == "gd")
                {
                    if (!server.Google.TryListRecursiveForRclone(rootFolder, out var entries))
                        return Task.FromResult(new RcloneResponse(3, "", RcloneFailure.Missing));
                    return Task.FromResult(new RcloneResponse(0, JsonSerializer.Serialize(entries), RcloneFailure.None));
                }
                else
                {
                    if (!server.Yandex.TryListRecursiveForRclone(rootFolder, out var entries))
                        return Task.FromResult(new RcloneResponse(3, "", RcloneFailure.Missing));
                    return Task.FromResult(new RcloneResponse(0, JsonSerializer.Serialize(entries), RcloneFailure.None));
                }
            }

            throw new NotSupportedException($"Unsupported mirror runner command: {string.Join(' ', args)}");
        }

        public async Task ReadFileAsync(RemoteLocation source, Func<Stream, CancellationToken, Task> consume, CancellationToken token)
        {
            var bytes = source.Name == "gd"
                ? server.Google.GetFileBytes(source.Folder)
                : server.Yandex.GetFileBytes(source.Folder);
            await using var ms = new MemoryStream(bytes, writable: false);
            await consume(ms, token);
        }
    }

    internal sealed record RcloneJsonEntry(
        string Path,
        long Size,
        DateTime ModTime,
        bool IsDir,
        Dictionary<string, string>? Hashes,
        string? MimeType,
        string? ID = null);

    /// <summary>
    /// Deterministic in-memory HTTP server implementing Google Drive REST API v3,
    /// Yandex Disk REST API v1, signed storage download/upload endpoints, and OAuth2 token refresh.
    /// </summary>
    private sealed class MockCloudHttpServer : HttpMessageHandler
    {
        private int _requestCounter;
        private int _idSequence;
        private int _sessionSequence;
        private int _googleDropTriggered;
        private readonly ConcurrentDictionary<string, ResumableSession> _resumableSessions = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, string> _yandexDownloads = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, (string Path, string OpId)> _yandexUploads = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, string> _yandexOperations = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, int> _yandexDownloadCounts = new(StringComparer.Ordinal);

        public GoogleStore Google { get; } = new();
        public YandexStore Yandex { get; } = new();

        public string GoogleAccessToken { get; private set; } = "gd-access-v1";
        public string GoogleRefreshToken { get; } = "gd-refresh-token";
        public string GoogleAccountPermissionId { get; set; } = "perm-google-1001";
        public long GoogleQuotaLimit { get; set; } = 10L * 1024 * 1024 * 1024;
        public long GoogleUsedBytes { get; set; } = 1L * 1024 * 1024 * 1024;

        public string YandexAccessToken { get; private set; } = "yd-access-v1";
        public string YandexRefreshToken { get; } = "yd-refresh-token";
        public string YandexUid { get; set; } = "99001122";
        public long YandexTotalBytes { get; set; } = 10L * 1024 * 1024 * 1024;
        public long YandexUsedBytes { get; set; } = 2L * 1024 * 1024 * 1024;

        public int GooglePartialAckFirstResumableChunkBytes { get; set; }
        public int GoogleDropAfterPartialCommitOnChunkIndex { get; set; } = -1;
        public bool TamperGoogleDownloadBytes { get; set; }
        public bool TamperYandexDownloadBytes { get; set; }
        public bool TamperGoogleCommittedHash { get; set; }
        public bool TamperYandexCommittedHash { get; set; }

        public int GoogleRefreshCount { get; private set; }
        public int YandexRefreshCount { get; private set; }
        public int GoogleResumableStatusQueries { get; private set; }
        public int GoogleAbortedUploadSessions { get; private set; }
        public int YandexDeletedStages { get; private set; }

        public Func<HttpRequestMessage, int, HttpResponseMessage?>? FaultInjector { get; set; }

        public HttpClient CreateHttpClient() => new(this, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };

        public NativeCloudAuthSource CreateAuthSource(HttpClient http) =>
            new(
                initialCredentials:
                [
                    new NativeCloudCredential(
                        Name: "gd",
                        Provider: "drive",
                        AccessToken: GoogleAccessToken,
                        TokenType: "Bearer",
                        ExpiresAt: DateTimeOffset.UtcNow.AddHours(1),
                        RefreshToken: GoogleRefreshToken,
                        ClientId: "synthetic-gd-client",
                        ClientSecret: "synthetic-gd-secret",
                        Scope: "drive.file"),
                    new NativeCloudCredential(
                        Name: "yd",
                        Provider: "yandex",
                        AccessToken: YandexAccessToken,
                        TokenType: "OAuth",
                        ExpiresAt: DateTimeOffset.UtcNow.AddHours(1),
                        RefreshToken: YandexRefreshToken,
                        ClientId: "synthetic-yd-client",
                        ClientSecret: "synthetic-yd-secret")
                ],
                httpClient: http,
                googleTokenEndpoint: new Uri("https://oauth2.googleapis.com/token"),
                yandexTokenEndpoint: new Uri("https://oauth.yandex.com/token"));

        public void RotateRequiredAccessTokens()
        {
            GoogleAccessToken = "gd-access-rotated-" + Guid.NewGuid().ToString("N")[..8];
            YandexAccessToken = "yd-access-rotated-" + Guid.NewGuid().ToString("N")[..8];
        }

        public void ExpireGoogleTokenOnly() =>
            GoogleAccessToken = "gd-access-rotated-" + Guid.NewGuid().ToString("N")[..8];

        public int YandexDownloadCount(string relativePath) =>
            _yandexDownloadCounts.GetValueOrDefault(relativePath, 0);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var reqNumber = Interlocked.Increment(ref _requestCounter);
            if (FaultInjector?.Invoke(request, reqNumber) is { } injected)
                return injected;

            var uri = request.RequestUri ?? throw new InvalidOperationException("Missing request URI.");
            return uri.Host switch
            {
                "oauth2.googleapis.com" => await HandleGoogleOAuthAsync(request, cancellationToken),
                "oauth.yandex.com" => await HandleYandexOAuthAsync(request, cancellationToken),
                "www.googleapis.com" or "upload.googleapis.com" => await HandleGoogleApiAsync(request, cancellationToken),
                "cloud-api.yandex.net" => await HandleYandexApiAsync(request, cancellationToken),
                "downloader.disk.yandex.net" => HandleYandexSignedDownload(request),
                "uploader.disk.yandex.net" => await HandleYandexSignedUploadAsync(request, cancellationToken),
                _ => JsonResponse(HttpStatusCode.NotFound, new { error = "UnknownMockHost" })
            };
        }

        private async Task<HttpResponseMessage> HandleGoogleOAuthAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var form = ParseForm(await request.Content!.ReadAsStringAsync(ct));
            if (form.GetValueOrDefault("grant_type") != "refresh_token" ||
                form.GetValueOrDefault("refresh_token") != GoogleRefreshToken)
                return JsonResponse(HttpStatusCode.BadRequest, new { error = "invalid_grant" });

            GoogleRefreshCount++;
            GoogleAccessToken = $"gd-refreshed-{GoogleRefreshCount}";
            return JsonResponse(HttpStatusCode.OK, new
            {
                access_token = GoogleAccessToken,
                token_type = "Bearer",
                expires_in = 3600
            });
        }

        private async Task<HttpResponseMessage> HandleYandexOAuthAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var form = ParseForm(await request.Content!.ReadAsStringAsync(ct));
            if (form.GetValueOrDefault("grant_type") != "refresh_token" ||
                form.GetValueOrDefault("refresh_token") != YandexRefreshToken)
                return JsonResponse(HttpStatusCode.BadRequest, new { error = "invalid_grant" });

            YandexRefreshCount++;
            YandexAccessToken = $"yd-refreshed-{YandexRefreshCount}";
            return JsonResponse(HttpStatusCode.OK, new
            {
                access_token = YandexAccessToken,
                token_type = "bearer",
                expires_in = 3600
            });
        }

        private async Task<HttpResponseMessage> HandleGoogleApiAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Headers.Authorization?.Scheme != "Bearer" ||
                request.Headers.Authorization.Parameter != GoogleAccessToken)
                return JsonResponse(HttpStatusCode.Unauthorized, new { error = new { message = "Invalid Credentials" } });

            var uri = request.RequestUri!;
            var path = uri.AbsolutePath;
            var query = ParseQuery(uri.Query);

            // Resumable session PUT / DELETE on upload.googleapis.com
            if (uri.Host == "upload.googleapis.com" && query.TryGetValue("upload_id", out var sessionId))
            {
                if (!_resumableSessions.TryGetValue(sessionId, out var session) || session.Aborted)
                    return JsonResponse(HttpStatusCode.NotFound, new { error = "SessionNotFound" });

                if (request.Method == HttpMethod.Delete)
                {
                    session.Aborted = true;
                    GoogleAbortedUploadSessions++;
                    return new HttpResponseMessage(HttpStatusCode.NoContent);
                }

                if (request.Method == HttpMethod.Put)
                {
                    var range = request.Content?.Headers.ContentRange;
                    var chunkBytes = request.Content is null ? [] : await request.Content.ReadAsByteArrayAsync(ct);

                    // Status query: Content-Range: bytes */total
                    if (chunkBytes.Length == 0 && range is { HasRange: false, Length: not null })
                    {
                        GoogleResumableStatusQueries++;
                        if (session.Committed is not null)
                            return JsonResponse(HttpStatusCode.OK, Google.FormatItemJson(session.Committed, TamperGoogleCommittedHash));

                        var resumeResp = new HttpResponseMessage((HttpStatusCode)308);
                        if (session.CommittedOffset > 0)
                            resumeResp.Headers.TryAddWithoutValidation("Range", $"bytes=0-{session.CommittedOffset - 1}");
                        return resumeResp;
                    }

                    var from = range?.From ?? 0;
                    if (from != session.CommittedOffset)
                        return JsonResponse(HttpStatusCode.BadRequest, new { error = "UnexpectedChunkOffset" });

                    session.ChunkAttempts++;
                    if (GooglePartialAckFirstResumableChunkBytes > 0 &&
                        session.CommittedOffset == 0 &&
                        chunkBytes.Length > GooglePartialAckFirstResumableChunkBytes &&
                        !session.PartialFirstChunkApplied)
                    {
                        session.PartialFirstChunkApplied = true;
                        Buffer.BlockCopy(chunkBytes, 0, session.Buffer, 0, GooglePartialAckFirstResumableChunkBytes);
                        session.CommittedOffset = GooglePartialAckFirstResumableChunkBytes;
                        var partial308 = new HttpResponseMessage((HttpStatusCode)308);
                        partial308.Headers.TryAddWithoutValidation("Range", $"bytes=0-{session.CommittedOffset - 1}");
                        return partial308;
                    }

                    if (GoogleDropAfterPartialCommitOnChunkIndex > 0 &&
                        session.ChunkAttempts == GoogleDropAfterPartialCommitOnChunkIndex &&
                        chunkBytes.Length >= 256 * 1024 &&
                        Interlocked.Exchange(ref _googleDropTriggered, 1) == 0)
                    {
                        var partialSave = Math.Min(256 * 1024, chunkBytes.Length);
                        Buffer.BlockCopy(chunkBytes, 0, session.Buffer, (int)session.CommittedOffset, partialSave);
                        session.CommittedOffset += partialSave;
                        return JsonResponse(HttpStatusCode.ServiceUnavailable, new { error = new { status = "UNAVAILABLE" } });
                    }

                    Buffer.BlockCopy(chunkBytes, 0, session.Buffer, (int)session.CommittedOffset, chunkBytes.Length);
                    session.CommittedOffset += chunkBytes.Length;

                    if (session.CommittedOffset < session.TotalLength)
                    {
                        var ack308 = new HttpResponseMessage((HttpStatusCode)308);
                        ack308.Headers.TryAddWithoutValidation("Range", $"bytes=0-{session.CommittedOffset - 1}");
                        return ack308;
                    }

                    session.Committed = Google.CommitFile(
                        session.ObjectId,
                        session.Name,
                        session.ParentId,
                        session.Buffer,
                        session.ModifiedUtc);
                    return JsonResponse(HttpStatusCode.OK, Google.FormatItemJson(session.Committed, TamperGoogleCommittedHash));
                }
            }

            if (request.Method == HttpMethod.Get && path == "/drive/v3/about")
            {
                return JsonResponse(HttpStatusCode.OK, new
                {
                    user = new { permissionId = GoogleAccountPermissionId },
                    storageQuota = new
                    {
                        limit = GoogleQuotaLimit.ToString(CultureInfo.InvariantCulture),
                        usage = GoogleUsedBytes.ToString(CultureInfo.InvariantCulture)
                    }
                });
            }

            if (request.Method == HttpMethod.Get && path == "/drive/v3/files/root")
                return JsonResponse(HttpStatusCode.OK, new { id = GoogleStore.RootId });

            if (request.Method == HttpMethod.Get && path == "/drive/v3/files/generateIds")
            {
                var count = query.TryGetValue("count", out var rawCount) && int.TryParse(rawCount, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n)
                    ? n
                    : 1;
                var ids = Enumerable.Range(0, count)
                    .Select(_ => $"gid_{Interlocked.Increment(ref _idSequence):D5}")
                    .ToArray();
                return JsonResponse(HttpStatusCode.OK, new { ids });
            }

            if (request.Method == HttpMethod.Get && path == "/drive/v3/files")
            {
                var q = query.GetValueOrDefault("q", "");
                var items = Google.QueryChildren(q);
                return JsonResponse(HttpStatusCode.OK, new
                {
                    files = items.Select(i => Google.FormatItemJson(i, tamperHash: false)).ToArray()
                });
            }

            if (request.Method == HttpMethod.Get && path.StartsWith("/drive/v3/files/", StringComparison.Ordinal))
            {
                var id = path["/drive/v3/files/".Length..];
                var item = Google.TryGetById(id);
                if (item is null)
                    return JsonResponse(HttpStatusCode.NotFound, new { error = "NotFound" });

                if (query.GetValueOrDefault("alt") == "media")
                    return BuildMediaDownloadResponse(item.Bytes, request.Headers.Range, TamperGoogleDownloadBytes);

                return JsonResponse(HttpStatusCode.OK, Google.FormatItemJson(item, TamperGoogleCommittedHash));
            }

            if (request.Method == HttpMethod.Post && path == "/drive/v3/files")
            {
                using var doc = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
                var root = doc.RootElement;
                var id = root.TryGetProperty("id", out var idProp) && idProp.ValueKind == JsonValueKind.String
                    ? idProp.GetString()!
                    : $"gid_{Interlocked.Increment(ref _idSequence):D5}";
                if (Google.TryGetById(id) is not null)
                    return JsonResponse(HttpStatusCode.Conflict, new { error = "DuplicateId" });

                var name = root.GetProperty("name").GetString()!;
                var parentId = root.GetProperty("parents")[0].GetString()!;
                var mimeType = root.TryGetProperty("mimeType", out var mimeProp) ? mimeProp.GetString() ?? "application/octet-stream" : "application/octet-stream";
                var mod = root.TryGetProperty("modifiedTime", out var modProp) && DateTimeOffset.TryParse(modProp.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dt)
                    ? dt.UtcDateTime
                    : DateTime.UtcNow;

                var created = mimeType == GoogleStore.FolderMime
                    ? Google.CommitFolder(id, name, parentId, mod)
                    : Google.CommitFile(id, name, parentId, [], mod);

                return JsonResponse(HttpStatusCode.OK, Google.FormatItemJson(created, TamperGoogleCommittedHash));
            }

            if (request.Method == HttpMethod.Post && path == "/upload/drive/v3/files")
            {
                var uploadType = query.GetValueOrDefault("uploadType");
                if (uploadType == "multipart")
                {
                    var (metaJson, payload) = await ParseMultipartRelatedAsync(request.Content!, ct);
                    using var doc = JsonDocument.Parse(metaJson);
                    var root = doc.RootElement;
                    var id = root.GetProperty("id").GetString()!;
                    if (Google.TryGetById(id) is not null)
                        return JsonResponse(HttpStatusCode.Conflict, new { error = "DuplicateId" });
                    var name = root.GetProperty("name").GetString()!;
                    var parentId = root.GetProperty("parents")[0].GetString()!;
                    var mod = root.TryGetProperty("modifiedTime", out var modProp) && DateTimeOffset.TryParse(modProp.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dt)
                        ? dt.UtcDateTime
                        : DateTime.UtcNow;
                    var created = Google.CommitFile(id, name, parentId, payload, mod);
                    return JsonResponse(HttpStatusCode.OK, Google.FormatItemJson(created, TamperGoogleCommittedHash));
                }

                if (uploadType == "resumable")
                {
                    using var doc = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
                    var root = doc.RootElement;
                    var id = root.GetProperty("id").GetString()!;
                    var name = root.GetProperty("name").GetString()!;
                    var parentId = root.GetProperty("parents")[0].GetString()!;
                    var mod = root.TryGetProperty("modifiedTime", out var modProp) && DateTimeOffset.TryParse(modProp.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dt)
                        ? dt.UtcDateTime
                        : DateTime.UtcNow;
                    var totalLength = request.Headers.TryGetValues("X-Upload-Content-Length", out var vals) &&
                        long.TryParse(vals.First(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var len)
                        ? len
                        : 0L;

                    var newSessionId = $"sess_{Interlocked.Increment(ref _sessionSequence):D5}";
                    _resumableSessions[newSessionId] = new ResumableSession(id, name, parentId, totalLength, mod);
                    var resp = new HttpResponseMessage(HttpStatusCode.OK);
                    resp.Headers.Location = new Uri($"https://upload.googleapis.com/upload/drive/v3/files?uploadType=resumable&upload_id={newSessionId}");
                    return resp;
                }
            }

            return JsonResponse(HttpStatusCode.NotFound, new { error = "UnknownGoogleEndpoint" });
        }

        private async Task<HttpResponseMessage> HandleYandexApiAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Headers.Authorization?.Scheme != "OAuth" ||
                request.Headers.Authorization.Parameter != YandexAccessToken)
                return JsonResponse(HttpStatusCode.Unauthorized, new { error = "UnauthorizedError" });

            var uri = request.RequestUri!;
            var path = uri.AbsolutePath;
            var query = ParseQuery(uri.Query);

            if (request.Method == HttpMethod.Get && path == "/v1/disk")
            {
                return JsonResponse(HttpStatusCode.OK, new
                {
                    user = new { uid = YandexUid },
                    total_space = YandexTotalBytes,
                    used_space = YandexUsedBytes
                });
            }

            if (request.Method == HttpMethod.Get && path == "/v1/disk/resources")
            {
                var rel = NormalizeYandexPath(query.GetValueOrDefault("path", "disk:/"));
                var limit = query.TryGetValue("limit", out var l) && int.TryParse(l, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedLimit)
                    ? parsedLimit
                    : 1000;
                var offset = query.TryGetValue("offset", out var o) && int.TryParse(o, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedOffset)
                    ? parsedOffset
                    : 0;

                var resource = Yandex.FormatResourceJson(rel, offset, limit, TamperYandexCommittedHash);
                return resource is null
                    ? JsonResponse(HttpStatusCode.NotFound, new { error = "DiskNotFoundError" })
                    : JsonResponse(HttpStatusCode.OK, resource);
            }

            if (request.Method == HttpMethod.Put && path == "/v1/disk/resources")
            {
                var rel = NormalizeYandexPath(query.GetValueOrDefault("path", ""));
                if (Yandex.ExistsAny(rel))
                    return JsonResponse(HttpStatusCode.Conflict, new { error = "DiskPathPointsToExistentDirectoryError" });
                if (!Yandex.ParentDirectoryExists(rel))
                    return JsonResponse(HttpStatusCode.Conflict, new { error = "DiskPathDoesntExistsError" });

                Yandex.AddDirectory(rel);
                return new HttpResponseMessage(HttpStatusCode.Created);
            }

            if (request.Method == HttpMethod.Delete && path == "/v1/disk/resources")
            {
                var rel = NormalizeYandexPath(query.GetValueOrDefault("path", ""));
                Yandex.Delete(rel);
                if (rel.Contains(".drivemover-", StringComparison.Ordinal) && rel.EndsWith(".partial", StringComparison.Ordinal))
                    YandexDeletedStages++;
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }

            if (request.Method == HttpMethod.Get && path == "/v1/disk/resources/download")
            {
                var rel = NormalizeYandexPath(query.GetValueOrDefault("path", ""));
                if (!Yandex.Exists(rel))
                    return JsonResponse(HttpStatusCode.NotFound, new { error = "DiskNotFoundError" });

                var dlId = Guid.NewGuid().ToString("N");
                _yandexDownloads[dlId] = rel;
                return JsonResponse(HttpStatusCode.OK, new
                {
                    href = $"https://downloader.disk.yandex.net/rdisk/{dlId}",
                    method = "GET"
                });
            }

            if (request.Method == HttpMethod.Get && path == "/v1/disk/resources/upload")
            {
                var rel = NormalizeYandexPath(query.GetValueOrDefault("path", ""));
                var overwrite = query.GetValueOrDefault("overwrite", "false");
                if (!overwrite.Equals("true", StringComparison.OrdinalIgnoreCase) && Yandex.ExistsAny(rel))
                    return JsonResponse(HttpStatusCode.Conflict, new { error = "DiskResourceAlreadyExistsError" });

                var upId = Guid.NewGuid().ToString("N");
                var opId = "op_" + Guid.NewGuid().ToString("N")[..10];
                _yandexUploads[upId] = (rel, opId);
                _yandexOperations[opId] = "in-progress";
                return JsonResponse(HttpStatusCode.OK, new
                {
                    href = $"https://uploader.disk.yandex.net/upload-target/{upId}",
                    operation_id = opId
                });
            }

            if (request.Method == HttpMethod.Get && path.StartsWith("/v1/disk/operations/", StringComparison.Ordinal))
            {
                var opId = path["/v1/disk/operations/".Length..];
                var status = _yandexOperations.GetValueOrDefault(opId, "success");
                return JsonResponse(HttpStatusCode.OK, new { status });
            }

            if (request.Method == HttpMethod.Post && path == "/v1/disk/resources/move")
            {
                var from = NormalizeYandexPath(query.GetValueOrDefault("from", ""));
                var to = NormalizeYandexPath(query.GetValueOrDefault("path", ""));
                var overwrite = query.GetValueOrDefault("overwrite", "false");
                if (!Yandex.Exists(from))
                    return JsonResponse(HttpStatusCode.NotFound, new { error = "DiskNotFoundError" });
                if (!overwrite.Equals("true", StringComparison.OrdinalIgnoreCase) && Yandex.ExistsAny(to))
                    return JsonResponse(HttpStatusCode.Conflict, new { error = "DiskResourceAlreadyExistsError" });

                Yandex.Move(from, to);
                return new HttpResponseMessage(HttpStatusCode.Created);
            }

            await Task.CompletedTask;
            return JsonResponse(HttpStatusCode.NotFound, new { error = "UnknownYandexEndpoint" });
        }

        private HttpResponseMessage HandleYandexSignedDownload(HttpRequestMessage request)
        {
            if (request.Headers.Authorization is not null)
                return JsonResponse(HttpStatusCode.BadRequest, new { error = "LeakedAuthorizationHeaderOnSignedUrl" });

            var dlId = request.RequestUri!.AbsolutePath["/rdisk/".Length..];
            if (!_yandexDownloads.TryGetValue(dlId, out var rel) || !Yandex.Exists(rel))
                return JsonResponse(HttpStatusCode.NotFound, new { error = "DownloadNotFound" });

            _yandexDownloadCounts.AddOrUpdate(rel, 1, (_, count) => count + 1);
            return BuildMediaDownloadResponse(Yandex.GetFileBytes(rel), request.Headers.Range, TamperYandexDownloadBytes);
        }

        private async Task<HttpResponseMessage> HandleYandexSignedUploadAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Headers.Authorization is not null)
                return JsonResponse(HttpStatusCode.BadRequest, new { error = "LeakedAuthorizationHeaderOnSignedUrl" });

            var upId = request.RequestUri!.AbsolutePath["/upload-target/".Length..];
            if (!_yandexUploads.TryGetValue(upId, out var target))
                return JsonResponse(HttpStatusCode.NotFound, new { error = "UploadTargetNotFound" });

            var payload = request.Content is null ? [] : await request.Content.ReadAsByteArrayAsync(ct);
            Yandex.AddFile(target.Path, payload, DateTime.UtcNow);
            _yandexOperations[target.OpId] = "success";
            return new HttpResponseMessage(HttpStatusCode.Created);
        }

        private static HttpResponseMessage BuildMediaDownloadResponse(byte[] originalBytes, RangeHeaderValue? rangeHeader, bool tamper)
        {
            var source = originalBytes;
            if (tamper && originalBytes.Length > 0)
            {
                source = (byte[])originalBytes.Clone();
                source[^1] ^= 0xFF;
            }

            if (rangeHeader?.Ranges.FirstOrDefault() is { From: long from } && from > 0)
            {
                if (from >= source.Length)
                    return new HttpResponseMessage(HttpStatusCode.RequestedRangeNotSatisfiable);

                var slice = source[(int)from..];
                var partial = new HttpResponseMessage(HttpStatusCode.PartialContent)
                {
                    Content = new ByteArrayContent(slice)
                };
                partial.Content.Headers.ContentLength = slice.Length;
                partial.Content.Headers.ContentRange = new ContentRangeHeaderValue(from, source.Length - 1, source.Length);
                return partial;
            }

            var ok = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(source)
            };
            ok.Content.Headers.ContentLength = source.Length;
            return ok;
        }

        private static async Task<(string MetadataJson, byte[] Payload)> ParseMultipartRelatedAsync(HttpContent content, CancellationToken ct)
        {
            var raw = await content.ReadAsByteArrayAsync(ct);
            var boundary = content.Headers.ContentType!.Parameters
                .First(p => p.Name.Equals("boundary", StringComparison.OrdinalIgnoreCase))
                .Value!.Trim('"');

            var delim = Encoding.ASCII.GetBytes("--" + boundary);
            var firstBoundary = IndexOfBytes(raw, delim, 0);
            var secondBoundary = IndexOfBytes(raw, delim, firstBoundary + delim.Length);
            var thirdBoundary = IndexOfBytes(raw, delim, secondBoundary + delim.Length);

            var part1BodyStart = FindHeaderBodySeparator(raw, firstBoundary + delim.Length);
            var metaJson = Encoding.UTF8.GetString(raw, part1BodyStart, secondBoundary - 2 - part1BodyStart).Trim();

            var part2BodyStart = FindHeaderBodySeparator(raw, secondBoundary + delim.Length);
            var payloadLen = thirdBoundary - 2 - part2BodyStart;
            var payload = new byte[payloadLen];
            Buffer.BlockCopy(raw, part2BodyStart, payload, 0, payloadLen);
            return (metaJson, payload);
        }

        private static int FindHeaderBodySeparator(byte[] data, int from)
        {
            var crlfCrlf = "\r\n\r\n"u8;
            var idx = IndexOfBytes(data, crlfCrlf, from);
            return idx + 4;
        }

        private static int IndexOfBytes(byte[] haystack, ReadOnlySpan<byte> needle, int start)
        {
            var pos = haystack.AsSpan(start).IndexOf(needle);
            return pos < 0 ? -1 : start + pos;
        }

        private static string NormalizeYandexPath(string apiPath)
        {
            if (apiPath.StartsWith("disk:/", StringComparison.Ordinal))
                return apiPath["disk:/".Length..].Trim('/');
            if (apiPath.StartsWith("app:/", StringComparison.Ordinal))
                return apiPath["app:/".Length..].Trim('/');
            return apiPath.Trim('/');
        }

        private static Dictionary<string, string> ParseQuery(string rawQuery)
        {
            var map = new Dictionary<string, string>(StringComparer.Ordinal);
            if (string.IsNullOrEmpty(rawQuery)) return map;
            foreach (var part in rawQuery.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var kv = part.Split('=', 2);
                var key = Uri.UnescapeDataString(kv[0]);
                var val = kv.Length == 2 ? Uri.UnescapeDataString(kv[1]) : "";
                map[key] = val;
            }
            return map;
        }

        private static Dictionary<string, string> ParseForm(string body) =>
            ParseQuery(body.Replace('+', ' '));

        private static HttpResponseMessage JsonResponse(HttpStatusCode status, object payload) =>
            new(status)
            {
                Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
            };

        private sealed class ResumableSession(string objectId, string name, string parentId, long totalLength, DateTime modifiedUtc)
        {
            public string ObjectId { get; } = objectId;
            public string Name { get; } = name;
            public string ParentId { get; } = parentId;
            public long TotalLength { get; } = totalLength;
            public DateTime ModifiedUtc { get; } = modifiedUtc;
            public byte[] Buffer { get; } = new byte[totalLength];
            public long CommittedOffset { get; set; }
            public int ChunkAttempts { get; set; }
            public bool PartialFirstChunkApplied { get; set; }
            public bool Aborted { get; set; }
            public GoogleItem? Committed { get; set; }
        }
    }

    private sealed record GoogleItem(
        string Id,
        string Name,
        string ParentId,
        string MimeType,
        byte[] Bytes,
        DateTime ModifiedUtc,
        bool IsNativeDoc);

    private sealed class GoogleStore
    {
        public const string RootId = "root_actual_id";
        public const string FolderMime = "application/vnd.google-apps.folder";

        private readonly object _lock = new();
        private readonly List<GoogleItem> _items = [];
        private int _seedCounter;

        public void AddDirectory(string relativePath)
        {
            lock (_lock)
            {
                var parentId = RootId;
                foreach (var segment in relativePath.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries))
                {
                    var existing = _items.FirstOrDefault(i => i.ParentId == parentId && i.Name == segment && i.MimeType == FolderMime);
                    if (existing is not null)
                    {
                        parentId = existing.Id;
                        continue;
                    }
                    var id = $"gseed_dir_{++_seedCounter:D4}";
                    _items.Add(new GoogleItem(id, segment, parentId, FolderMime, [], DateTime.UtcNow, IsNativeDoc: false));
                    parentId = id;
                }
            }
        }

        public void AddFile(string relativePath, byte[] content, DateTime modifiedUtc, bool allowDuplicateSibling = false)
        {
            lock (_lock)
            {
                var normalized = relativePath.Trim('/');
                var lastSlash = normalized.LastIndexOf('/');
                var folder = lastSlash > 0 ? normalized[..lastSlash] : "";
                var name = lastSlash >= 0 ? normalized[(lastSlash + 1)..] : normalized;
                if (folder.Length > 0) AddDirectory(folder);
                var parentId = ResolveFolderIdUnsafe(folder) ?? throw new InvalidOperationException("Missing parent.");
                if (!allowDuplicateSibling)
                    _items.RemoveAll(i => i.ParentId == parentId && i.Name == name);
                var id = $"gseed_file_{++_seedCounter:D4}";
                _items.Add(new GoogleItem(id, name, parentId, "application/octet-stream", (byte[])content.Clone(), modifiedUtc, IsNativeDoc: false));
            }
        }

        public void AddNativeDocument(string relativePath, string mimeType, DateTime modifiedUtc)
        {
            lock (_lock)
            {
                var normalized = relativePath.Trim('/');
                var lastSlash = normalized.LastIndexOf('/');
                var folder = lastSlash > 0 ? normalized[..lastSlash] : "";
                var name = lastSlash >= 0 ? normalized[(lastSlash + 1)..] : normalized;
                if (folder.Length > 0) AddDirectory(folder);
                var parentId = ResolveFolderIdUnsafe(folder) ?? throw new InvalidOperationException("Missing parent.");
                var id = $"gseed_doc_{++_seedCounter:D4}";
                _items.Add(new GoogleItem(id, name, parentId, mimeType, [], modifiedUtc, IsNativeDoc: true));
            }
        }

        public GoogleItem CommitFolder(string id, string name, string parentId, DateTime modifiedUtc)
        {
            lock (_lock)
            {
                var normParent = NormalizeParentId(parentId);
                var item = new GoogleItem(id, name, normParent, FolderMime, [], modifiedUtc, IsNativeDoc: false);
                _items.Add(item);
                return item;
            }
        }

        public GoogleItem CommitFile(string id, string name, string parentId, byte[] bytes, DateTime modifiedUtc)
        {
            lock (_lock)
            {
                var normParent = NormalizeParentId(parentId);
                var item = new GoogleItem(id, name, normParent, "application/octet-stream", (byte[])bytes.Clone(), modifiedUtc, IsNativeDoc: false);
                _items.Add(item);
                return item;
            }
        }

        public GoogleItem? TryGetById(string id)
        {
            lock (_lock)
            {
                var norm = NormalizeParentId(id);
                return _items.FirstOrDefault(i => i.Id == norm);
            }
        }

        public IReadOnlyList<GoogleItem> QueryChildren(string q)
        {
            lock (_lock)
            {
                // Format: '<parentId>' in parents [and name = '<escaped>'] and trashed = false
                var firstQuote = q.IndexOf('\'');
                var secondQuote = q.IndexOf('\'', firstQuote + 1);
                var parentId = NormalizeParentId(q[(firstQuote + 1)..secondQuote]);

                string? nameFilter = null;
                const string nameMarker = "and name = '";
                var markerIdx = q.IndexOf(nameMarker, StringComparison.Ordinal);
                if (markerIdx >= 0)
                {
                    var start = markerIdx + nameMarker.Length;
                    var sb = new StringBuilder();
                    for (var i = start; i < q.Length; i++)
                    {
                        if (q[i] == '\\' && i + 1 < q.Length)
                        {
                            sb.Append(q[++i]);
                            continue;
                        }
                        if (q[i] == '\'') break;
                        sb.Append(q[i]);
                    }
                    nameFilter = sb.ToString();
                }

                return _items
                    .Where(i => i.ParentId == parentId && (nameFilter is null || i.Name == nameFilter))
                    .ToArray();
            }
        }

        public bool Exists(string relativePath)
        {
            lock (_lock)
                return FindByPathUnsafe(relativePath) is { MimeType: not FolderMime };
        }

        public bool DirectoryExists(string relativePath)
        {
            lock (_lock)
                return ResolveFolderIdUnsafe(relativePath) is not null;
        }

        public byte[] GetFileBytes(string relativePath)
        {
            lock (_lock)
            {
                var item = FindByPathUnsafe(relativePath) ?? throw new FileNotFoundException(relativePath);
                return (byte[])item.Bytes.Clone();
            }
        }

        public bool TryListRecursiveForRclone(string rootFolder, out List<RcloneJsonEntry> entries)
        {
            lock (_lock)
            {
                entries = [];
                var startParent = ResolveFolderIdUnsafe(rootFolder);
                if (startParent is null) return false;

                var queue = new Queue<(string FolderId, string Prefix)>();
                queue.Enqueue((startParent, ""));
                while (queue.Count > 0)
                {
                    var (folderId, prefix) = queue.Dequeue();
                    foreach (var item in _items.Where(i => i.ParentId == folderId))
                    {
                        var rel = prefix.Length == 0 ? item.Name : $"{prefix}/{item.Name}";
                        if (item.MimeType == FolderMime)
                        {
                            entries.Add(new RcloneJsonEntry(rel, 0, item.ModifiedUtc, IsDir: true, Hashes: null, item.MimeType, item.Id));
                            queue.Enqueue((item.Id, rel));
                        }
                        else
                        {
                            var hashes = item.IsNativeDoc ? null : ComputeGoogleHashes(item.Bytes, tamper: false);
                            var size = item.IsNativeDoc ? -1L : item.Bytes.Length;
                            entries.Add(new RcloneJsonEntry(rel, size, item.ModifiedUtc, IsDir: false, hashes, item.MimeType, item.Id));
                        }
                    }
                }
                return true;
            }
        }

        public object FormatItemJson(GoogleItem item, bool tamperHash)
        {
            if (item.MimeType == FolderMime || item.IsNativeDoc)
            {
                return new
                {
                    id = item.Id,
                    name = item.Name,
                    parents = new[] { item.ParentId },
                    mimeType = item.MimeType,
                    modifiedTime = item.ModifiedUtc.ToString("O", CultureInfo.InvariantCulture),
                    trashed = false
                };
            }

            var hashes = ComputeGoogleHashes(item.Bytes, tamperHash);
            return new
            {
                id = item.Id,
                name = item.Name,
                parents = new[] { item.ParentId },
                mimeType = item.MimeType,
                size = item.Bytes.Length.ToString(CultureInfo.InvariantCulture),
                modifiedTime = item.ModifiedUtc.ToString("O", CultureInfo.InvariantCulture),
                md5Checksum = hashes["md5"],
                sha1Checksum = hashes["sha1"],
                sha256Checksum = hashes["sha256"],
                trashed = false
            };
        }

        private static Dictionary<string, string> ComputeGoogleHashes(byte[] bytes, bool tamper)
        {
            if (tamper)
            {
                return new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["md5"] = new string('f', 32),
                    ["sha1"] = new string('f', 40),
                    ["sha256"] = new string('f', 64)
                };
            }

            return new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["md5"] = Convert.ToHexStringLower(MD5.HashData(bytes)),
                ["sha1"] = Convert.ToHexStringLower(SHA1.HashData(bytes)),
                ["sha256"] = Convert.ToHexStringLower(SHA256.HashData(bytes))
            };
        }

        private static string NormalizeParentId(string id) => id == "root" ? RootId : id;

        private string? ResolveFolderIdUnsafe(string folder)
        {
            var normalized = folder.Trim('/');
            if (normalized.Length == 0) return RootId;
            var parentId = RootId;
            foreach (var part in normalized.Split('/'))
            {
                var next = _items.FirstOrDefault(i => i.ParentId == parentId && i.Name == part && i.MimeType == FolderMime);
                if (next is null) return null;
                parentId = next.Id;
            }
            return parentId;
        }

        private GoogleItem? FindByPathUnsafe(string relativePath)
        {
            var normalized = relativePath.Trim('/');
            var lastSlash = normalized.LastIndexOf('/');
            var folder = lastSlash > 0 ? normalized[..lastSlash] : "";
            var name = lastSlash >= 0 ? normalized[(lastSlash + 1)..] : normalized;
            var parentId = ResolveFolderIdUnsafe(folder);
            if (parentId is null) return null;
            return _items.FirstOrDefault(i => i.ParentId == parentId && i.Name == name);
        }
    }

    private sealed class YandexStore
    {
        private sealed record YandexNode(string Path, bool IsDir, byte[] Bytes, DateTime ModifiedUtc);

        private readonly object _lock = new();
        private readonly Dictionary<string, YandexNode> _nodes = new(StringComparer.Ordinal)
        {
            [""] = new("", IsDir: true, [], DateTime.UtcNow)
        };

        public void AddDirectory(string relativePath)
        {
            lock (_lock)
            {
                var current = "";
                foreach (var segment in relativePath.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries))
                {
                    current = current.Length == 0 ? segment : $"{current}/{segment}";
                    if (!_nodes.ContainsKey(current))
                        _nodes[current] = new YandexNode(current, IsDir: true, [], DateTime.UtcNow);
                }
            }
        }

        public void AddFile(string relativePath, byte[] bytes, DateTime modifiedUtc)
        {
            lock (_lock)
            {
                var norm = relativePath.Trim('/');
                var slash = norm.LastIndexOf('/');
                if (slash > 0) AddDirectory(norm[..slash]);
                _nodes[norm] = new YandexNode(norm, IsDir: false, (byte[])bytes.Clone(), modifiedUtc);
            }
        }

        public bool Exists(string relativePath)
        {
            lock (_lock)
                return _nodes.TryGetValue(relativePath.Trim('/'), out var node) && !node.IsDir;
        }

        public bool DirectoryExists(string relativePath)
        {
            lock (_lock)
                return _nodes.TryGetValue(relativePath.Trim('/'), out var node) && node.IsDir;
        }

        public bool ExistsAny(string relativePath)
        {
            lock (_lock)
                return _nodes.ContainsKey(relativePath.Trim('/'));
        }

        public bool ParentDirectoryExists(string relativePath)
        {
            lock (_lock)
            {
                var norm = relativePath.Trim('/');
                var slash = norm.LastIndexOf('/');
                var parent = slash > 0 ? norm[..slash] : "";
                return _nodes.TryGetValue(parent, out var node) && node.IsDir;
            }
        }

        public byte[] GetFileBytes(string relativePath)
        {
            lock (_lock)
            {
                if (!_nodes.TryGetValue(relativePath.Trim('/'), out var node) || node.IsDir)
                    throw new FileNotFoundException(relativePath);
                return (byte[])node.Bytes.Clone();
            }
        }

        public bool Delete(string relativePath)
        {
            lock (_lock)
                return _nodes.Remove(relativePath.Trim('/'));
        }

        public void Move(string fromRelative, string toRelative)
        {
            lock (_lock)
            {
                var from = fromRelative.Trim('/');
                var to = toRelative.Trim('/');
                var node = _nodes[from];
                _nodes.Remove(from);
                _nodes[to] = node with { Path = to };
            }
        }

        public bool TryListRecursiveForRclone(string rootFolder, out List<RcloneJsonEntry> entries)
        {
            lock (_lock)
            {
                entries = [];
                var normRoot = rootFolder.Trim('/');
                if (!_nodes.TryGetValue(normRoot, out var rootNode) || !rootNode.IsDir)
                    return false;

                var prefix = normRoot.Length == 0 ? "" : normRoot + "/";
                foreach (var node in _nodes.Values.OrderBy(n => n.Path, StringComparer.Ordinal))
                {
                    if (node.Path.Length == 0 || node.Path == normRoot) continue;
                    if (prefix.Length > 0 && !node.Path.StartsWith(prefix, StringComparison.Ordinal)) continue;
                    var rel = node.Path[prefix.Length..];
                    if (node.IsDir)
                    {
                        entries.Add(new RcloneJsonEntry(rel, 0, node.ModifiedUtc, IsDir: true, Hashes: null, MimeType: null));
                    }
                    else
                    {
                        var hashes = new Dictionary<string, string>(StringComparer.Ordinal)
                        {
                            ["md5"] = Convert.ToHexStringLower(MD5.HashData(node.Bytes)),
                            ["sha256"] = Convert.ToHexStringLower(SHA256.HashData(node.Bytes))
                        };
                        entries.Add(new RcloneJsonEntry(rel, node.Bytes.Length, node.ModifiedUtc, IsDir: false, hashes, "application/octet-stream"));
                    }
                }
                return true;
            }
        }

        public object? FormatResourceJson(string relativePath, int offset, int limit, bool tamperHash)
        {
            lock (_lock)
            {
                var norm = relativePath.Trim('/');
                if (!_nodes.TryGetValue(norm, out var node))
                    return null;

                var name = norm.Contains('/') ? norm[(norm.LastIndexOf('/') + 1)..] : (norm.Length == 0 ? "disk" : norm);
                if (!node.IsDir)
                {
                    var md5 = tamperHash ? new string('e', 32) : Convert.ToHexStringLower(MD5.HashData(node.Bytes));
                    var sha256 = tamperHash ? new string('e', 64) : Convert.ToHexStringLower(SHA256.HashData(node.Bytes));
                    return new
                    {
                        type = "file",
                        name,
                        size = node.Bytes.Length,
                        modified = node.ModifiedUtc.ToString("O", CultureInfo.InvariantCulture),
                        mime_type = "application/octet-stream",
                        md5,
                        sha256
                    };
                }

                var directChildren = _nodes.Values
                    .Where(child => child.Path.Length > 0 && ParentOf(child.Path) == norm)
                    .OrderBy(child => child.Path, StringComparer.Ordinal)
                    .ToArray();

                var items = directChildren
                    .Skip(offset)
                    .Take(limit)
                    .Select(child =>
                    {
                        var childName = child.Path.Contains('/') ? child.Path[(child.Path.LastIndexOf('/') + 1)..] : child.Path;
                        if (child.IsDir)
                        {
                            return (object)new
                            {
                                type = "dir",
                                name = childName,
                                modified = child.ModifiedUtc.ToString("O", CultureInfo.InvariantCulture)
                            };
                        }

                        return new
                        {
                            type = "file",
                            name = childName,
                            size = child.Bytes.Length,
                            modified = child.ModifiedUtc.ToString("O", CultureInfo.InvariantCulture),
                            mime_type = "application/octet-stream",
                            md5 = Convert.ToHexStringLower(MD5.HashData(child.Bytes)),
                            sha256 = Convert.ToHexStringLower(SHA256.HashData(child.Bytes))
                        };
                    })
                    .ToArray();

                return new
                {
                    type = "dir",
                    name,
                    resource_id = "app_root_resource_01",
                    _embedded = new
                    {
                        total = directChildren.Length,
                        items
                    }
                };
            }
        }

        private static string ParentOf(string path) => path.Contains('/') ? path[..path.LastIndexOf('/')] : "";
    }
}
