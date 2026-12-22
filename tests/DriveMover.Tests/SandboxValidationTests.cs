using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using DriveMover.Application;
using DriveMover.Domain;
using DriveMover.Engines.Native;
using DriveMover.Engines.Rclone;
using DriveMover.Infrastructure;
using Microsoft.Data.Sqlite;

namespace DriveMover.Tests;

public sealed class SandboxValidationTests : IDisposable
{
    private readonly string _root = Directory.CreateDirectory(
        Path.Combine(Path.GetTempPath(), "DriveMover.SandboxValidation", Guid.NewGuid().ToString("N"))).FullName;

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RamOnlyAudit_SmallFilePipelineAndMultiChunkStreaming_NeverStagePayloadsOnDisk(bool yandexToGoogle)
    {
        var stateDir = Directory.CreateDirectory(Path.Combine(_root, "state")).FullName;
        var tempDir = Directory.CreateDirectory(Path.Combine(_root, "temp")).FullName;
        using var harness = new SandboxCloudHarness(stateDir, tempDir);
        var sourceCloud = yandexToGoogle ? harness.Yandex : harness.Google;
        var sourceRemote = yandexToGoogle ? "yandex" : "google";
        var targetRemote = yandexToGoogle ? "google" : "yandex";

        var canaries = new List<byte[]>();
        for (var i = 0; i < 6; i++)
        {
            var marker = Encoding.ASCII.GetBytes($"DM_RAM_AUDIT_CANARY_SMALL_{i:D2}_PAYLOAD!");
            canaries.Add(marker);
            sourceCloud.PutFile($"src/batch/small-{i:D2}.bin", BuildSyntheticPayload(12 * 1024 + i * 17, marker, (byte)(0x20 + i)));
        }
        for (var i = 0; i < 2; i++)
        {
            var marker = Encoding.ASCII.GetBytes($"DM_RAM_AUDIT_CANARY_LARGE_{i:D2}_STREAM!!");
            canaries.Add(marker);
            sourceCloud.PutFile($"src/large/nested-{i}/chunked-{i:D2}.bin",
                BuildSyntheticPayload(2 * 1024 * 1024 + 371 + i * 29, marker, (byte)(0x50 + i)));
        }

        var midFlightAudits = 0;
        harness.OnPayloadInFlight = () =>
        {
            Interlocked.Increment(ref midFlightAudits);
            AssertNoCanariesOrStagingFilesOnDisk([stateDir, tempDir], canaries);
        };

        var runtime = new AppRuntime(stateDir);
        runtime.Settings.Save(runtime.Settings.Load() with { PersistFolderMetadata = true });
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var router = new MigrationRouter([new NativeTransferEngine(), harness.Engine]);
        var host = new WorkerHost(runtime, router).RunAsync(timeout.Token);
        try
        {
            var request = new MigrationRequest(
                $"rclone://{sourceRemote}/src",
                $"rclone://{targetRemote}/dst",
                BufferMiB: 1,
                ZeroLocalFileCopies: true,
                Engine: EnginePreference.Rclone,
                ParallelTransfers: 2,
                MemoryBudgetMiB: 64);

            var plan = await harness.Engine.PlanAsync(request, timeout.Token);
            Assert.True(plan.CanStart, FormatBlockingIssues(plan));
            Assert.Equal(8, plan.Files.Count);

            var jobId = await runtime.Worker.SubmitAsync(plan, timeout.Token);
            JobSummary summary;
            while (true)
            {
                summary = await runtime.Worker.GetSummaryAsync(jobId, timeout.Token);
                if (summary.State is not (JobState.Queued or JobState.Running)) break;
                AssertNoCanariesOrStagingFilesOnDisk([stateDir, tempDir], canaries);
                await Task.Delay(25, timeout.Token);
            }

            Assert.Equal(JobState.Verified, summary.State);
            Assert.Equal(8, summary.Result!.FilesVerified);
            Assert.Equal(plan.TotalBytes, summary.Result.BytesVerified);
            Assert.True(summary.Result.ProviderVerified);
            Assert.True(midFlightAudits >= 8, $"Expected mid-flight disk audits for streamed payloads, observed {midFlightAudits}.");
            Assert.True(File.Exists(Path.Combine(stateDir, "jobs.sqlite")));
            if (yandexToGoogle)
                Assert.True(File.Exists(Path.Combine(stateDir, "folder-metadata.json")));

            AssertNoCanariesOrStagingFilesOnDisk([stateDir, tempDir], canaries);
        }
        finally
        {
            await timeout.CancelAsync();
            try { await host; } catch (OperationCanceledException) { }
            SqliteConnection.ClearAllPools();
        }
    }

    [Fact]
    public async Task RamOnlyAudit_PinnedRcloneMemoryOnlySnapshotStreaming_WritesZeroPayloadOrTempConfigFilesToDisk()
    {
        var stateDir = Directory.CreateDirectory(Path.Combine(_root, "rclone-state")).FullName;
        var tempDir = Directory.CreateDirectory(Path.Combine(_root, "rclone-temp")).FullName;
        var externalFixtureDir = Directory.CreateDirectory(Path.Combine(_root, "external-source-only")).FullName;

        var provisioner = new RcloneProvisioner(stateDir);
        await provisioner.InstallAsync();

        var canary = Encoding.ASCII.GetBytes("DM_PINNED_RCLONE_PIPE_CANARY_99!");
        var payload = BuildSyntheticPayload(2 * 1024 * 1024 + 113, canary, 0x6B);
        var md5 = Convert.ToHexString(MD5.HashData(payload)).ToLowerInvariant();
        await File.WriteAllBytesAsync(Path.Combine(externalFixtureDir, "pipe-fixture.bin"), payload);

        var owned = new OwnedProcesses(Path.Combine(stateDir, "worker-processes"), provisioner.ExecutablePath);
        var liveRunner = new RcloneProcess(provisioner, Path.Combine(stateDir, "unused.conf"), owned);
        var snapshot = new RcloneReadSnapshot("syntheticpipe", new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["type"] = "alias",
            ["remote"] = externalFixtureDir.Replace('\\', '/')
        });
        var boundReader = liveRunner.WithSnapshot(snapshot);

        var receivedChunks = new List<int>();
        var midStreamAudits = 0;
        using var streamed = new MemoryStream();
        await boundReader.ReadFileAsync(new RemoteLocation("syntheticpipe", "pipe-fixture.bin"), async (stream, ct) =>
        {
            var chunk = new byte[512 * 1024];
            while (true)
            {
                var read = await stream.ReadAsync(chunk, ct);
                if (read == 0) break;
                receivedChunks.Add(read);
                Interlocked.Increment(ref midStreamAudits);
                AssertNoCanariesOrStagingFilesOnDisk([stateDir, tempDir], [canary]);
                await streamed.WriteAsync(chunk.AsMemory(0, read), ct);
            }
        }, CancellationToken.None);

        Assert.Equal(payload.Length, streamed.Length);
        Assert.Equal(md5, Convert.ToHexString(MD5.HashData(streamed.ToArray())).ToLowerInvariant());
        Assert.True(midStreamAudits >= 4);
        AssertNoCanariesOrStagingFilesOnDisk([stateDir, tempDir], [canary]);
        Assert.Null(owned.Recover());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OAuthExpiry_MidTransferHttp401AndExpiredCloudAccess_RefreshesReverifiesBindingsAndFinishesWithoutDuplicates(bool yandexToGoogle)
    {
        var stateDir = Directory.CreateDirectory(Path.Combine(_root, $"oauth-{yandexToGoogle}")).FullName;
        var tempDir = Directory.CreateDirectory(Path.Combine(_root, $"oauth-temp-{yandexToGoogle}")).FullName;
        using var harness = new SandboxCloudHarness(stateDir, tempDir);
        var sourceCloud = yandexToGoogle ? harness.Yandex : harness.Google;
        var destinationCloud = yandexToGoogle ? harness.Google : harness.Yandex;
        var sourceRemote = yandexToGoogle ? "yandex" : "google";
        var targetRemote = yandexToGoogle ? "google" : "yandex";

        for (var i = 0; i < 4; i++)
            sourceCloud.PutFile($"src/small-{i:D2}.txt", Encoding.UTF8.GetBytes($"synthetic-small-oauth-{i:D2}-payload"));
        sourceCloud.PutFile("src/multi-chunk.bin",
            BuildSyntheticPayload(1024 * 1024 + 512, Encoding.ASCII.GetBytes("DM_OAUTH_MULTICHUNK_MARKER_0001!"), 0x3A));

        var request = new MigrationRequest(
            $"rclone://{sourceRemote}/src",
            $"rclone://{targetRemote}/dst",
            BufferMiB: 1,
            ZeroLocalFileCopies: true,
            Engine: EnginePreference.Rclone,
            ParallelTransfers: 1,
            MemoryBudgetMiB: 64);

        var plan = await harness.Engine.PlanAsync(request);
        Assert.True(plan.CanStart, FormatBlockingIssues(plan));
        var initialFingerprint = File.ReadAllBytes(harness.ConfigPath);

        var destinationExpiredOnce = 0;
        var sourceExpiredOnce = 0;
        var yandexStageUploads = 0;

        harness.FaultInjector = (httpRequest, _) =>
        {
            var uri = httpRequest.RequestUri!;
            if (uri.Host == "uploader.dst.yandex.net" && httpRequest.Method == HttpMethod.Put)
                Interlocked.Increment(ref yandexStageUploads);

            // Trigger destination token expiry mid-publication after file 0 has already succeeded:
            // - For Google destination: fail multipart upload with 401 after IDs were reserved.
            // - For Yandex destination: fail /resources/move with 401 AFTER the cloud stage was uploaded,
            //   verifying the retry refreshes OAuth and moves the existing stage without re-uploading payload!
            var isTargetUpload = (yandexToGoogle && uri.AbsolutePath == "/upload/drive/v3/files" && httpRequest.Method == HttpMethod.Post) ||
                (!yandexToGoogle && uri.AbsolutePath.EndsWith("/resources/move", StringComparison.Ordinal));
            if (destinationCloud.CommittedFileCount >= 1 && isTargetUpload && Interlocked.CompareExchange(ref destinationExpiredOnce, 1, 0) == 0)
            {
                harness.InvalidateToken(targetRemote, rotateOnRefreshToSameAccount: true);
                return UnauthorizedZeroDelay();
            }

            // Also expire source token mid-batch (both clock expiry and HTTP 401) before a subsequent read.
            var isSourceDownload = (yandexToGoogle && uri.AbsolutePath.EndsWith("/resources/download", StringComparison.Ordinal)) ||
                (!yandexToGoogle && uri.AbsolutePath.StartsWith("/drive/v3/files/", StringComparison.Ordinal) &&
                 uri.Query.Contains("alt=media", StringComparison.Ordinal));
            if (destinationCloud.CommittedFileCount >= 2 && isSourceDownload && Interlocked.CompareExchange(ref sourceExpiredOnce, 1, 0) == 0)
            {
                harness.ExpireTokenClock(sourceRemote);
                harness.InvalidateToken(sourceRemote, rotateOnRefreshToSameAccount: true);
                return UnauthorizedZeroDelay();
            }

            return null;
        };

        var samples = new List<MigrationProgress>();
        var result = await harness.Engine.ExecutePlanAsync(plan, new InlineProgress(samples.Add));

        Assert.Equal(5, result.FilesVerified);
        Assert.Equal(plan.TotalBytes, result.BytesVerified);
        Assert.True(result.ProviderVerified);
        Assert.Empty(result.VerificationIssues!);
        Assert.Equal(MigrationPhase.Completed, samples[^1].Phase);
        Assert.Equal(1, destinationExpiredOnce);
        Assert.Equal(1, sourceExpiredOnce);
        Assert.True(harness.RefreshCount(targetRemote) >= 1);
        Assert.True(harness.RefreshCount(sourceRemote) >= 1);
        Assert.False(initialFingerprint.AsSpan().SequenceEqual(File.ReadAllBytes(harness.ConfigPath)));

        // Zero duplicate objects on destination (and for Yandex, 5 files = exactly 5 stage uploads,
        // proving the 401 on /resources/move reused the verified stage without re-uploading bytes).
        Assert.Equal(5, destinationCloud.CommittedFileCount);
        Assert.Equal(5, destinationCloud.TotalFileObjectsIncludingDuplicates);
        if (!yandexToGoogle)
        {
            Assert.Equal(5, yandexStageUploads);
            Assert.Equal(0, harness.Yandex.StagingFileCount);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OAuthExpiry_RefreshReturningMismatchedAccountBinding_AbortsImmediatelyWithoutDuplicateOrUnauthorizedWrites(bool mismatchOnSource)
    {
        var stateDir = Directory.CreateDirectory(Path.Combine(_root, $"oauth-mismatch-{mismatchOnSource}")).FullName;
        var tempDir = Directory.CreateDirectory(Path.Combine(_root, $"oauth-mismatch-temp-{mismatchOnSource}")).FullName;
        using var harness = new SandboxCloudHarness(stateDir, tempDir);

        for (var i = 0; i < 3; i++)
            harness.Yandex.PutFile($"src/item-{i:D2}.bin",
                BuildSyntheticPayload(300 * 1024 + i * 17, Encoding.ASCII.GetBytes($"DM_MISMATCH_ACCOUNT_{i:D2}!"), (byte)(0x30 + i)));

        var request = new MigrationRequest(
            "rclone://yandex/src",
            "rclone://google/dst",
            BufferMiB: 1,
            ZeroLocalFileCopies: true,
            Engine: EnginePreference.Rclone,
            ParallelTransfers: 1,
            MemoryBudgetMiB: 64);

        var plan = await harness.Engine.PlanAsync(request);
        Assert.True(plan.CanStart, FormatBlockingIssues(plan));

        var hijackedToken = "";
        var triggered = 0;
        harness.FaultInjector = (httpRequest, _) =>
        {
            var uri = httpRequest.RequestUri!;
            var match = (mismatchOnSource && uri.AbsolutePath.EndsWith("/resources/download", StringComparison.Ordinal)) ||
                (!mismatchOnSource && uri.AbsolutePath == "/upload/drive/v3/files" && httpRequest.Method == HttpMethod.Post);
            if (harness.Google.CommittedFileCount >= 1 && match && Interlocked.CompareExchange(ref triggered, 1, 0) == 0)
            {
                if (mismatchOnSource)
                {
                    hijackedToken = harness.InvalidateToken("yandex", rotateOnRefreshToSameAccount: false,
                        replacementAccountId: "different-yandex-uid-99999");
                    return UnauthorizedZeroDelay();
                }
                hijackedToken = harness.InvalidateToken("google", rotateOnRefreshToSameAccount: false,
                    replacementAccountId: "different-google-permission-99999");
                return UnauthorizedZeroDelay();
            }

            // Never permit any upload or download bearing the hijacked token.
            if (hijackedToken.Length > 0 && httpRequest.Headers.Authorization?.Parameter == hijackedToken &&
                uri.AbsolutePath is not ("/drive/v3/about" or "/v1/disk"))
            {
                throw new InvalidOperationException($"Unreviewed token reached provider operation: {httpRequest.Method} {uri.AbsolutePath}");
            }

            return null;
        };

        var error = await Assert.ThrowsAsync<IOException>(() => harness.Engine.ExecutePlanAsync(plan));
        Assert.Contains("account or root changed", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, triggered);
        Assert.Equal(1, harness.Google.CommittedFileCount);
        Assert.Equal(1, harness.Google.TotalFileObjectsIncludingDuplicates);
    }

    [Fact]
    public async Task RateLimits_Http429And503WithRetryAfter_ReducesParallelismRespectsRetryAfterGraduallyRecoversAndRecordsTelemetry()
    {
        var stateDir = Directory.CreateDirectory(Path.Combine(_root, "ratelimit-state")).FullName;
        var tempDir = Directory.CreateDirectory(Path.Combine(_root, "ratelimit-temp")).FullName;
        using var harness = new SandboxCloudHarness(stateDir, tempDir);

        const int totalFiles = 22;
        for (var i = 0; i < totalFiles; i++)
            harness.Yandex.PutFile($"src/rate-{i:D2}.txt", Encoding.UTF8.GetBytes($"synthetic-rate-limit-payload-{i:D2}"));

        var request = new MigrationRequest(
            "rclone://yandex/src",
            "rclone://google/dst",
            BufferMiB: 1,
            ZeroLocalFileCopies: true,
            Engine: EnginePreference.Rclone,
            ParallelTransfers: 4,
            MemoryBudgetMiB: 64,
            ApiRequestsPerSecond: 80);

        var plan = await harness.Engine.PlanAsync(request);
        Assert.True(plan.CanStart, FormatBlockingIssues(plan));

        var tuning = new TransferTuning(plan.Request);
        tuning.Configure(new TransferSettings(Parallel: 4, ApiRate: 80, Automatic: true));
        Assert.Equal(4, tuning.Status.CurrentParallel);

        var observedParallel = new ConcurrentQueue<int>();
        observedParallel.Enqueue(tuning.Status.CurrentParallel);

        var throttleStep = 0;
        long retry429StartTimestamp = 0;
        var retry429Elapsed = TimeSpan.Zero;
        var retryAfterHeader = TimeSpan.FromSeconds(1);

        harness.FaultInjector = (httpRequest, _) =>
        {
            var uri = httpRequest.RequestUri!;
            observedParallel.Enqueue(tuning.Status.CurrentParallel);

            if (uri.AbsolutePath == "/upload/drive/v3/files" && httpRequest.Method == HttpMethod.Post)
            {
                var step = Interlocked.Increment(ref throttleStep);
                if (step == 1)
                {
                    retry429StartTimestamp = Stopwatch.GetTimestamp();
                    var tooMany = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
                    tooMany.Headers.RetryAfter = new RetryConditionHeaderValue(retryAfterHeader);
                    return tooMany;
                }
                if (step == 2 && retry429StartTimestamp != 0 && retry429Elapsed == TimeSpan.Zero)
                {
                    // Second concurrent worker encounters 503 with Retry-After, halving 2 -> 1.
                    var unavailable = new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
                    unavailable.Headers.RetryAfter = new RetryConditionHeaderValue(retryAfterHeader);
                    return unavailable;
                }
                if (retry429StartTimestamp != 0 && retry429Elapsed == TimeSpan.Zero)
                {
                    retry429Elapsed = Stopwatch.GetElapsedTime(retry429StartTimestamp);
                }
            }

            return null;
        };

        var samples = new List<MigrationProgress>();
        MigrationResult result;
        using (tuning.Attach())
        {
            result = await harness.Engine.ExecutePlanAsync(plan, new InlineProgress(sample =>
            {
                lock (samples) samples.Add(sample);
                observedParallel.Enqueue(tuning.Status.CurrentParallel);
            }));
        }

        var parallelHistory = observedParallel.ToArray();
        Assert.Equal(totalFiles, result.FilesVerified);
        Assert.Equal(plan.TotalBytes, result.BytesVerified);
        Assert.Empty(result.VerificationIssues!);

        // Backoff reduced 4 -> 2 -> 1, respected Retry-After >= 1s, and gradually recovered (+1 per 8 files: 1 -> 2 -> 3) without exceeding cap 4.
        Assert.Contains(2, parallelHistory);
        Assert.Contains(1, parallelHistory);
        Assert.True(retry429Elapsed >= TimeSpan.FromMilliseconds(850),
            $"Expected Retry-After delay >= 850ms, observed {retry429Elapsed.TotalMilliseconds:F0}ms.");
        Assert.InRange(tuning.Status.CurrentParallel, 3, 4);
        Assert.All(parallelHistory, value => Assert.InRange(value, 1, 4));

        // Telemetry recorded retries, RetryAt deadline, throttle waits and API wait time.
        Assert.Contains(samples, sample => sample.Phase == MigrationPhase.Retrying && sample.RetryAt is not null);
        Assert.Equal(2, samples[^1].RetryCount);
        Assert.True(samples[^1].ThrottleWaits > 0, "Expected positive ThrottleWaits telemetry.");
        Assert.True(samples[^1].ApiWaitSeconds > 0, "Expected positive ApiWaitSeconds telemetry.");
        Assert.Equal(totalFiles, harness.Google.TotalFileObjectsIncludingDuplicates);
    }

    [Theory]
    [InlineData("md5")]
    [InlineData("sha256")]
    public async Task Checksums_PrePublishSourceDigestMismatchInPrefetch_AbortsUploadBeforeDestinationMutation(string algorithm)
    {
        var stateDir = Directory.CreateDirectory(Path.Combine(_root, $"prefetch-hash-{algorithm}")).FullName;
        var tempDir = Directory.CreateDirectory(Path.Combine(_root, $"prefetch-hash-temp-{algorithm}")).FullName;
        using var harness = new SandboxCloudHarness(stateDir, tempDir) { HashAlgorithms = [algorithm] };

        for (var i = 0; i < 4; i++)
            harness.Yandex.PutFile($"src/file-{i:D2}.bin", Encoding.UTF8.GetBytes($"verified-source-bytes-{i:D2}"));

        var request = new MigrationRequest(
            "rclone://yandex/src",
            "rclone://google/dst",
            BufferMiB: 1,
            ZeroLocalFileCopies: true,
            Engine: EnginePreference.Rclone,
            ParallelTransfers: 2,
            MemoryBudgetMiB: 64);

        var plan = await harness.Engine.PlanAsync(request);
        Assert.True(plan.CanStart, FormatBlockingIssues(plan));

        // Simulate silent source payload corruption on download (same byte length, mutated content)
        // after listing metadata was checked, so PrefetchAsync catches the digest mismatch before upload.
        harness.Yandex.CorruptDownloadPayload("src/file-01.bin",
            Encoding.UTF8.GetBytes("CORRUPTED-SOURCE-BYTE-01"));

        var uploadedNames = new ConcurrentBag<string>();
        harness.FaultInjector = (httpRequest, ct) =>
        {
            if (httpRequest.RequestUri!.AbsolutePath == "/upload/drive/v3/files" && httpRequest.Method == HttpMethod.Post)
            {
                var parts = Assert.IsType<MultipartContent>(httpRequest.Content).ToArray();
                using var doc = JsonDocument.Parse(parts[0].ReadAsStringAsync(ct).GetAwaiter().GetResult());
                uploadedNames.Add(doc.RootElement.GetProperty("name").GetString()!);
            }
            return null;
        };

        var error = await Assert.ThrowsAsync<IOException>(() => harness.Engine.ExecutePlanAsync(plan));
        Assert.Contains("Source checksum changed before publication", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("file-01.bin", uploadedNames);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Checksums_PostPublishDestinationProviderHashMismatch_ReportsUnverifiedWithIssuesAndPreservesExistingData(bool yandexToGoogle)
    {
        var stateDir = Directory.CreateDirectory(Path.Combine(_root, $"post-hash-{yandexToGoogle}")).FullName;
        var tempDir = Directory.CreateDirectory(Path.Combine(_root, $"post-hash-temp-{yandexToGoogle}")).FullName;
        using var harness = new SandboxCloudHarness(stateDir, tempDir);
        var sourceCloud = yandexToGoogle ? harness.Yandex : harness.Google;
        var destinationCloud = yandexToGoogle ? harness.Google : harness.Yandex;
        var sourceRemote = yandexToGoogle ? "yandex" : "google";
        var targetRemote = yandexToGoogle ? "google" : "yandex";

        var identicalBytes = Encoding.UTF8.GetBytes("identical-verified-content");
        var unrelatedBytes = Encoding.UTF8.GetBytes("unrelated-destination-content-must-stay");
        var validCopyBytes = Encoding.UTF8.GetBytes("fresh-valid-copied-content");
        var corruptedCopyBytes = Encoding.UTF8.GetBytes("copied-content-with-bad-provider-hash");

        sourceCloud.PutFile("src/already-identical.txt", identicalBytes);
        sourceCloud.PutFile("src/valid-copy.txt", validCopyBytes);
        sourceCloud.PutFile("src/corrupted-on-provider.txt", corruptedCopyBytes);

        destinationCloud.PutFile("dst/already-identical.txt", identicalBytes);
        destinationCloud.PutFile("dst/unrelated-existing.txt", unrelatedBytes);
        destinationCloud.OverrideListingHash("dst/corrupted-on-provider.txt",
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["md5"] = new string('f', 32),
                ["sha256"] = new string('f', 64)
            });

        var request = new MigrationRequest(
            $"rclone://{sourceRemote}/src",
            $"rclone://{targetRemote}/dst",
            BufferMiB: 1,
            ZeroLocalFileCopies: true,
            Engine: EnginePreference.Rclone,
            ParallelTransfers: 2,
            MemoryBudgetMiB: 64);

        var plan = await harness.Engine.PlanAsync(request);
        Assert.True(plan.CanStart, FormatBlockingIssues(plan));
        Assert.Equal(1, plan.IdenticalFiles);
        Assert.Equal(3, plan.Files.Count);

        var samples = new List<MigrationProgress>();
        var result = await harness.Engine.ExecutePlanAsync(plan, new InlineProgress(samples.Add));

        Assert.Equal(MigrationPhase.Unverified, samples[^1].Phase);
        Assert.True(result.ProviderVerified);
        Assert.Equal(2, result.FilesVerified);
        Assert.Equal(identicalBytes.Length + validCopyBytes.Length, result.BytesVerified);

        var issue = Assert.Single(result.VerificationIssues!);
        Assert.True(issue.IsBlocking);
        Assert.Equal("corrupted-on-provider.txt", issue.Path);
        Assert.Contains("No matching common provider hash", issue.Message, StringComparison.Ordinal);

        // Existing destination data and source data are strictly preserved.
        Assert.Equal(unrelatedBytes, destinationCloud.ReadCommittedBytes("dst/unrelated-existing.txt"));
        Assert.Equal(identicalBytes, destinationCloud.ReadCommittedBytes("dst/already-identical.txt"));
        Assert.Equal(validCopyBytes, destinationCloud.ReadCommittedBytes("dst/valid-copy.txt"));
        Assert.Equal(3, sourceCloud.CommittedFileCount);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InterruptionRecovery_CancelMidBatchThenReExecuteSameReviewedPlan_DetectsVerifiedAsIdenticalAndCompletesRemaining(bool yandexToGoogle)
    {
        var stateDir = Directory.CreateDirectory(Path.Combine(_root, $"interrupt-{yandexToGoogle}")).FullName;
        var tempDir = Directory.CreateDirectory(Path.Combine(_root, $"interrupt-temp-{yandexToGoogle}")).FullName;
        using var harness = new SandboxCloudHarness(stateDir, tempDir);
        var sourceCloud = yandexToGoogle ? harness.Yandex : harness.Google;
        var destinationCloud = yandexToGoogle ? harness.Google : harness.Yandex;
        var sourceRemote = yandexToGoogle ? "yandex" : "google";
        var targetRemote = yandexToGoogle ? "google" : "yandex";

        for (var i = 0; i < 4; i++)
            sourceCloud.PutFile($"src/docs/small-{i:D2}.txt", Encoding.UTF8.GetBytes($"interrupt-small-payload-{i:D2}"));
        for (var i = 0; i < 2; i++)
            sourceCloud.PutFile($"src/media/sub-{i}/large-{i:D2}.bin",
                BuildSyntheticPayload(2 * 1024 * 1024 + 19 + i * 13, Encoding.ASCII.GetBytes($"DM_INTERRUPT_LARGE_{i:D2}_PAYLOAD!!"), (byte)(0x41 + i)));

        var request = new MigrationRequest(
            $"rclone://{sourceRemote}/src",
            $"rclone://{targetRemote}/dst",
            BufferMiB: 1,
            ZeroLocalFileCopies: true,
            Engine: EnginePreference.Rclone,
            ParallelTransfers: 1,
            MemoryBudgetMiB: 64);

        var plan = await harness.Engine.PlanAsync(request);
        Assert.True(plan.CanStart, FormatBlockingIssues(plan));
        Assert.Equal(6, plan.Files.Count);

        using var cancelAttempt1 = new CancellationTokenSource();
        harness.OnLargeUploadSlice = () =>
        {
            // Cancel mid-stream once at least 2 small files are already committed and a large upload is mid-flight.
            if (destinationCloud.CommittedFileCount >= 2)
                cancelAttempt1.Cancel();
        };

        var canceled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            harness.Engine.ExecutePlanAsync(plan, cancellationToken: cancelAttempt1.Token));
        if (!yandexToGoogle)
            Assert.Contains("Cloud staging objects may remain: rclone://yandex/dst/", canceled.Message, StringComparison.Ordinal);

        harness.OnLargeUploadSlice = null;
        var committedPathsBeforeResume = destinationCloud.CommittedRelativePaths("dst");
        Assert.InRange(committedPathsBeforeResume.Count, 2, 4);
        var committedBytesBeforeResume = plan.Files
            .Where(file => committedPathsBeforeResume.Contains(file.RelativePath))
            .Sum(file => file.Length);

        // Track uploads on Attempt 2 to verify previously committed files are never re-read or re-uploaded.
        harness.ResetRequestCounters();
        var recoverySamples = new List<MigrationProgress>();
        var recovered = await harness.Engine.ExecutePlanAsync(plan, new InlineProgress(recoverySamples.Add));

        Assert.Equal(6, recovered.FilesVerified);
        Assert.Equal(plan.TotalBytes, recovered.BytesVerified);
        Assert.Equal(plan.TotalBytes - committedBytesBeforeResume, recovered.BytesCopied);
        Assert.True(recovered.ProviderVerified);
        Assert.Empty(recovered.VerificationIssues!);

        // Revalidation classified the already-committed files as FileDisposition.Identical before copying remaining files.
        Assert.Contains(recoverySamples, sample => sample.Phase == MigrationPhase.Copying &&
            sample.VerifiedFiles == committedPathsBeforeResume.Count &&
            sample.VerifiedBytes == committedBytesBeforeResume);
        foreach (var alreadyCommitted in committedPathsBeforeResume)
            Assert.DoesNotContain(alreadyCommitted, harness.UploadedRelativePathsSinceReset);
        Assert.Equal(6, destinationCloud.TotalFileObjectsIncludingDuplicates);

        // Third execution of the same reviewed plan confirms 100% Identical disposition and zero bytes copied/sent.
        harness.ResetRequestCounters();
        var idempotent = await harness.Engine.ExecutePlanAsync(plan);
        Assert.Equal(6, idempotent.FilesVerified);
        Assert.Equal(0, idempotent.BytesCopied);
        Assert.Empty(harness.UploadedRelativePathsSinceReset);
        Assert.Equal(6, destinationCloud.TotalFileObjectsIncludingDuplicates);
    }

    private static byte[] BuildSyntheticPayload(int length, ReadOnlySpan<byte> canary, byte fill)
    {
        var bytes = new byte[length];
        bytes.AsSpan().Fill(fill);
        canary.CopyTo(bytes.AsSpan(0, canary.Length));
        if (length >= canary.Length * 2)
            canary.CopyTo(bytes.AsSpan(length - canary.Length, canary.Length));
        return bytes;
    }

    private static void AssertNoCanariesOrStagingFilesOnDisk(IEnumerable<string> directories, IReadOnlyList<byte[]> canaries)
    {
        foreach (var directory in directories)
        {
            if (!Directory.Exists(directory)) continue;
            foreach (var path in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
            {
                var name = Path.GetFileName(path);
                Assert.False(name.EndsWith(".partial", StringComparison.OrdinalIgnoreCase),
                    $"Unexpected payload staging file on local disk: {name}");
                Assert.False(name.StartsWith("small-", StringComparison.OrdinalIgnoreCase) ||
                             name.StartsWith("chunked-", StringComparison.OrdinalIgnoreCase),
                    $"Unexpected payload filename staged locally: {name}");

                if (name.EndsWith(".lock", StringComparison.OrdinalIgnoreCase))
                {
                    try { Assert.Equal(0, new FileInfo(path).Length); }
                    catch (FileNotFoundException) { }
                    continue;
                }
                if (name is "rclone.exe" or "rclone") continue;

                byte[]? content = null;
                for (var attempt = 0; attempt < 5; attempt++)
                {
                    try
                    {
                        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                        content = new byte[stream.Length];
                        var offset = 0;
                        while (offset < content.Length)
                        {
                            var read = stream.Read(content, offset, content.Length - offset);
                            if (read == 0) break;
                            offset += read;
                        }
                        break;
                    }
                    catch (FileNotFoundException) { break; }
                    catch (DirectoryNotFoundException) { break; }
                    catch (IOException) when (attempt < 4) { Thread.Sleep(15); }
                    catch (IOException) when (name.StartsWith("jobs.sqlite", StringComparison.OrdinalIgnoreCase)) { break; }
                }
                if (content is null) continue;

                foreach (var canary in canaries)
                {
                    Assert.False(content.AsSpan().IndexOf(canary) >= 0,
                        $"RAM-only violation: payload canary bytes found inside local file '{name}'.");
                }
            }
        }
    }

    private static HttpResponseMessage UnauthorizedZeroDelay()
    {
        var response = new HttpResponseMessage(HttpStatusCode.Unauthorized);
        response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.Zero);
        return response;
    }

    private static string FormatBlockingIssues(MigrationPlan plan) =>
        string.Join("; ", plan.Issues.Where(issue => issue.IsBlocking).Select(issue => $"{issue.Path}: {issue.Message}"));

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        for (var attempt = 0; ; attempt++)
        {
            if (!Directory.Exists(_root)) return;
            try { Directory.Delete(_root, recursive: true); return; }
            catch (IOException) when (attempt < 15) { Thread.Sleep(150); }
            catch (UnauthorizedAccessException) when (attempt < 15) { Thread.Sleep(150); }
        }
    }

    private sealed class InlineProgress(Action<MigrationProgress> report) : IProgress<MigrationProgress>
    {
        public void Report(MigrationProgress value) => report(value);
    }

    private sealed class SandboxCloudHarness : IDisposable
    {
        private readonly HttpClient _http;
        private readonly SandboxRunner _runner;
        private readonly ConcurrentDictionary<string, int> _refreshes = new(StringComparer.Ordinal);
        private readonly ConcurrentBag<string> _uploadedPaths = [];
        private int _tokenSequence;

        public SandboxCloudHarness(string stateDir, string tempDir)
        {
            _ = tempDir;
            ConfigPath = Path.Combine(stateDir, "rclone.conf");
            Google = new InMemoryProviderStore("drive");
            Yandex = new InMemoryProviderStore("yandex");
            GoogleAuth = new ProviderAuthState("google-token-initial", "google-perm-1001", DateTimeOffset.UtcNow.AddHours(1));
            YandexAuth = new ProviderAuthState("yandex-token-initial", "yandex-uid-2002", DateTimeOffset.UtcNow.AddHours(1));

            _runner = new SandboxRunner(this);
            WriteConfigSnapshot();
            Connections = new CloudConnections(_runner, ConfigPath);
            _http = new HttpClient(new SandboxHttpHandler(this)) { Timeout = Timeout.InfiniteTimeSpan };
            Publisher = new CloudPublisher(_runner, Connections, _http, () => Path.Combine(stateDir, "folder-metadata.json"));
            Engine = new RcloneTransferEngine(_runner, Connections, Publisher);
        }

        public string ConfigPath { get; }
        public InMemoryProviderStore Google { get; }
        public InMemoryProviderStore Yandex { get; }
        public ProviderAuthState GoogleAuth { get; }
        public ProviderAuthState YandexAuth { get; }
        public CloudConnections Connections { get; }
        public CloudPublisher Publisher { get; }
        public RcloneTransferEngine Engine { get; }
        public string[] HashAlgorithms { get; set; } = ["md5", "sha256"];
        public Action? OnPayloadInFlight { get; set; }
        public Action? OnLargeUploadSlice { get; set; }
        public Func<HttpRequestMessage, CancellationToken, HttpResponseMessage?>? FaultInjector { get; set; }
        public IReadOnlyCollection<string> UploadedRelativePathsSinceReset => _uploadedPaths.ToArray();

        public void ResetRequestCounters()
        {
            while (_uploadedPaths.TryTake(out _)) { }
        }

        public int RefreshCount(string remote) => _refreshes.GetValueOrDefault(remote);

        public void ExpireTokenClock(string remote)
        {
            var auth = AuthFor(remote);
            lock (auth.Sync) auth.Expiry = DateTimeOffset.UtcNow.AddSeconds(-5);
            WriteConfigSnapshot();
        }

        public string InvalidateToken(string remote, bool rotateOnRefreshToSameAccount, string? replacementAccountId = null)
        {
            var auth = AuthFor(remote);
            var nextToken = $"{remote}-token-refreshed-{Interlocked.Increment(ref _tokenSequence)}";
            lock (auth.Sync)
            {
                auth.InvalidatedTokens.Add(auth.CurrentToken);
                auth.PendingRefreshToken = nextToken;
                auth.PendingRefreshAccountId = rotateOnRefreshToSameAccount
                    ? auth.AccountId
                    : replacementAccountId ?? throw new ArgumentNullException(nameof(replacementAccountId));
            }
            return nextToken;
        }

        private ProviderAuthState AuthFor(string remote) => remote switch
        {
            "google" => GoogleAuth,
            "yandex" => YandexAuth,
            _ => throw new InvalidOperationException($"Unknown sandbox remote '{remote}'.")
        };

        private void PerformRefresh(string remote)
        {
            var auth = AuthFor(remote);
            lock (auth.Sync)
            {
                var next = auth.PendingRefreshToken ?? $"{remote}-token-auto-{Interlocked.Increment(ref _tokenSequence)}";
                if (auth.PendingRefreshAccountId is { } nextAccount)
                    auth.AccountId = nextAccount;
                auth.CurrentToken = next;
                auth.Expiry = DateTimeOffset.UtcNow.AddHours(1);
                auth.PendingRefreshToken = null;
                auth.PendingRefreshAccountId = null;
            }
            _refreshes.AddOrUpdate(remote, 1, (_, count) => count + 1);
            WriteConfigSnapshot();
        }

        private string DumpConfigJson()
        {
            string googleToken, yandexToken;
            DateTimeOffset googleExpiry, yandexExpiry;
            lock (GoogleAuth.Sync) { googleToken = GoogleAuth.CurrentToken; googleExpiry = GoogleAuth.Expiry; }
            lock (YandexAuth.Sync) { yandexToken = YandexAuth.CurrentToken; yandexExpiry = YandexAuth.Expiry; }

            return JsonSerializer.Serialize(new
            {
                google = new
                {
                    type = "drive",
                    scope = "drive",
                    token = JsonSerializer.Serialize(new { access_token = googleToken, token_type = "Bearer", expiry = googleExpiry.ToString("O", CultureInfo.InvariantCulture) })
                },
                yandex = new
                {
                    type = "yandex",
                    app_folder = "false",
                    token = JsonSerializer.Serialize(new { access_token = yandexToken, token_type = "OAuth", expiry = yandexExpiry.ToString("O", CultureInfo.InvariantCulture) })
                }
            });
        }

        private void WriteConfigSnapshot() => File.WriteAllText(ConfigPath, DumpConfigJson());

        private void RecordUploadedPath(string fullCloudPath)
        {
            const string prefix = "dst/";
            var index = fullCloudPath.IndexOf(prefix, StringComparison.Ordinal);
            _uploadedPaths.Add(index >= 0 ? fullCloudPath[(index + prefix.Length)..] : fullCloudPath);
        }

        public void Dispose() => _http.Dispose();

        public sealed class ProviderAuthState(string initialToken, string accountId, DateTimeOffset expiry)
        {
            public object Sync { get; } = new();
            public string CurrentToken { get; set; } = initialToken;
            public string AccountId { get; set; } = accountId;
            public DateTimeOffset Expiry { get; set; } = expiry;
            public HashSet<string> InvalidatedTokens { get; } = new(StringComparer.Ordinal);
            public string? PendingRefreshToken { get; set; }
            public string? PendingRefreshAccountId { get; set; }

            public bool IsTokenValid(string? token, out string activeAccount)
            {
                lock (Sync)
                {
                    activeAccount = AccountId;
                    return !string.IsNullOrEmpty(token) && token == CurrentToken && !InvalidatedTokens.Contains(token);
                }
            }
        }

        public sealed class InMemoryProviderStore(string provider)
        {
            private static readonly DateTime FixedModTime = new(2026, 2, 15, 12, 0, 0, DateTimeKind.Utc);
            private readonly object _gate = new();
            private readonly HashSet<string> _directories = new(StringComparer.Ordinal) { "" };
            private readonly List<CloudFileObject> _files = [];
            private readonly Dictionary<string, string> _googleFolderIds = new(StringComparer.Ordinal) { [""] = "root" };
            private readonly Dictionary<string, string> _googleIdToPath = new(StringComparer.Ordinal) { ["root"] = "" };
            private readonly Dictionary<string, byte[]> _corruptedDownloads = new(StringComparer.Ordinal);
            private readonly Dictionary<string, Dictionary<string, string>> _listingHashOverrides = new(StringComparer.Ordinal);
            private readonly Dictionary<string, ResumableSession> _resumableSessions = new(StringComparer.Ordinal);
            private readonly Dictionary<string, string> _yandexUploadTargets = new(StringComparer.Ordinal);
            private readonly Dictionary<string, string> _yandexDownloadTargets = new(StringComparer.Ordinal);
            private int _idCounter;

            public int CommittedFileCount
            {
                get
                {
                    lock (_gate) return _files.Count(file => !IsStagingPath(file.Path));
                }
            }

            public int TotalFileObjectsIncludingDuplicates
            {
                get
                {
                    lock (_gate) return _files.Count(file => !IsStagingPath(file.Path));
                }
            }

            public int StagingFileCount
            {
                get
                {
                    lock (_gate) return _files.Count(file => IsStagingPath(file.Path));
                }
            }

            public HashSet<string> CommittedRelativePaths(string root)
            {
                var prefix = Normalize(root) + "/";
                lock (_gate)
                {
                    return _files
                        .Where(file => !IsStagingPath(file.Path) && file.Path.StartsWith(prefix, StringComparison.Ordinal))
                        .Select(file => file.Path[prefix.Length..])
                        .ToHashSet(StringComparer.Ordinal);
                }
            }

            public void PutFile(string path, byte[] bytes)
            {
                var normalized = Normalize(path);
                lock (_gate)
                {
                    EnsureAncestorsLocked(normalized);
                    var id = $"gd-seed-{++_idCounter:D4}";
                    var parentPath = ParentOf(normalized);
                    var parentId = _googleFolderIds[parentPath];
                    _files.RemoveAll(existing => existing.Path == normalized);
                    _files.Add(new CloudFileObject(id, normalized, NameOf(normalized), parentId, bytes.ToArray(), FixedModTime));
                }
            }

            public byte[] ReadCommittedBytes(string path)
            {
                var normalized = Normalize(path);
                lock (_gate)
                {
                    return _files.Single(file => file.Path == normalized).Bytes.ToArray();
                }
            }

            public void CorruptDownloadPayload(string path, byte[] corruptedBytes)
            {
                lock (_gate) _corruptedDownloads[Normalize(path)] = corruptedBytes.ToArray();
            }

            public void OverrideListingHash(string path, Dictionary<string, string> hashes)
            {
                lock (_gate) _listingHashOverrides[Normalize(path)] = new Dictionary<string, string>(hashes, StringComparer.Ordinal);
            }

            public byte[] DownloadByPath(string path)
            {
                var normalized = Normalize(path);
                lock (_gate)
                {
                    if (_corruptedDownloads.TryGetValue(normalized, out var corrupted)) return corrupted;
                    var file = _files.FirstOrDefault(item => item.Path == normalized)
                        ?? throw new FileNotFoundException($"Missing synthetic cloud object: {normalized}");
                    return file.Bytes;
                }
            }

            public byte[]? DownloadByGoogleId(string id)
            {
                lock (_gate)
                {
                    var file = _files.FirstOrDefault(item => item.Id == id);
                    if (file is null) return null;
                    return _corruptedDownloads.TryGetValue(file.Path, out var corrupted) ? corrupted : file.Bytes;
                }
            }

            public string[] GenerateGoogleIds(int count)
            {
                lock (_gate)
                {
                    return Enumerable.Range(0, count).Select(_ => $"gd-gen-{++_idCounter:D4}").ToArray();
                }
            }

            public List<(string Id, string Name, string MimeType)> QueryGoogleChildren(string parentId, string? exactName)
            {
                lock (_gate)
                {
                    var results = new List<(string Id, string Name, string MimeType)>();
                    if (_googleIdToPath.TryGetValue(parentId, out var parentPath))
                    {
                        foreach (var dir in _directories)
                        {
                            if (dir.Length == 0 || ParentOf(dir) != parentPath) continue;
                            var name = NameOf(dir);
                            if (exactName is not null && name != exactName) continue;
                            results.Add((_googleFolderIds[dir], name, "application/vnd.google-apps.folder"));
                        }
                    }
                    foreach (var file in _files.Where(file => file.ParentId == parentId))
                    {
                        if (exactName is not null && file.Name != exactName) continue;
                        results.Add((file.Id, file.Name, "application/octet-stream"));
                    }
                    return results;
                }
            }

            public bool TryCreateGoogleFolder(string id, string name, string parentId)
            {
                lock (_gate)
                {
                    if (_googleIdToPath.ContainsKey(id) || _files.Any(file => file.Id == id)) return false;
                    var parentPath = _googleIdToPath[parentId];
                    var path = parentPath.Length == 0 ? name : $"{parentPath}/{name}";
                    _directories.Add(path);
                    _googleFolderIds[path] = id;
                    _googleIdToPath[id] = path;
                    return true;
                }
            }

            public bool TryCommitGoogleFile(string id, string name, string parentId, byte[] bytes, DateTime? modifiedUtc, out string committedPath)
            {
                lock (_gate)
                {
                    committedPath = "";
                    if (_files.Any(file => file.Id == id) || _googleIdToPath.ContainsKey(id)) return false;
                    var parentPath = _googleIdToPath[parentId];
                    committedPath = parentPath.Length == 0 ? name : $"{parentPath}/{name}";
                    _files.Add(new CloudFileObject(id, committedPath, name, parentId, bytes.ToArray(), modifiedUtc ?? FixedModTime));
                    return true;
                }
            }

            public CloudFileObject? GetGoogleFileById(string id)
            {
                lock (_gate) return _files.FirstOrDefault(file => file.Id == id);
            }

            public string CreateResumableSession(string id, string name, string parentId, long totalLength, DateTime? modifiedUtc)
            {
                lock (_gate)
                {
                    var sessionId = $"session-{++_idCounter:D4}";
                    _resumableSessions[sessionId] = new ResumableSession(id, name, parentId, totalLength, modifiedUtc);
                    return sessionId;
                }
            }

            public ResumableSession GetResumableSession(string sessionId)
            {
                lock (_gate) return _resumableSessions[sessionId];
            }

            public bool EnsureYandexDirectory(string diskPath)
            {
                var normalized = StripYandexPrefix(diskPath);
                lock (_gate)
                {
                    if (_files.Any(file => file.Path == normalized)) return false;
                    if (normalized.Length > 0)
                    {
                        var parent = ParentOf(normalized);
                        if (!_directories.Contains(parent))
                            throw new InvalidOperationException($"Parent folder '{parent}' does not exist.");
                    }
                    return _directories.Add(normalized);
                }
            }

            public (string? Kind, CloudFileObject? File) InspectYandexPath(string diskPath)
            {
                var normalized = StripYandexPrefix(diskPath);
                lock (_gate)
                {
                    if (_directories.Contains(normalized)) return ("dir", null);
                    var file = _files.FirstOrDefault(item => item.Path == normalized);
                    return file is null ? (null, null) : ("file", file);
                }
            }

            public string? AllocateYandexUploadTicket(string diskPath)
            {
                var normalized = StripYandexPrefix(diskPath);
                lock (_gate)
                {
                    if (_files.Any(file => file.Path == normalized) || _directories.Contains(normalized))
                        return null;
                    var ticket = $"ul-{++_idCounter:D4}";
                    _yandexUploadTargets[ticket] = normalized;
                    return ticket;
                }
            }

            public string CommitYandexUploadTicket(string ticket, byte[] bytes)
            {
                lock (_gate)
                {
                    var path = _yandexUploadTargets[ticket];
                    EnsureAncestorsLocked(path);
                    _files.RemoveAll(file => file.Path == path);
                    _files.Add(new CloudFileObject($"yd-{++_idCounter:D4}", path, NameOf(path), "", bytes.ToArray(), FixedModTime));
                    return path;
                }
            }

            public string? AllocateYandexDownloadTicket(string diskPath)
            {
                var normalized = StripYandexPrefix(diskPath);
                lock (_gate)
                {
                    if (!_files.Any(file => file.Path == normalized)) return null;
                    var ticket = $"dl-{++_idCounter:D4}";
                    _yandexDownloadTargets[ticket] = normalized;
                    return ticket;
                }
            }

            public byte[] ConsumeYandexDownloadTicket(string ticket)
            {
                string path;
                lock (_gate) path = _yandexDownloadTargets[ticket];
                return DownloadByPath(path);
            }

            public (HttpStatusCode Status, string? FinalPath) MoveYandexFile(string fromDiskPath, string toDiskPath)
            {
                var from = StripYandexPrefix(fromDiskPath);
                var to = StripYandexPrefix(toDiskPath);
                lock (_gate)
                {
                    var staged = _files.FirstOrDefault(file => file.Path == from);
                    if (staged is null) return (HttpStatusCode.NotFound, null);
                    if (_files.Any(file => file.Path == to) || _directories.Contains(to))
                        return (HttpStatusCode.Conflict, null);
                    _files.Remove(staged);
                    _files.Add(staged with { Path = to, Name = NameOf(to) });
                    return (HttpStatusCode.Created, to);
                }
            }

            public (bool Exists, string Json) ListJson(string folder, IReadOnlyList<string> hashAlgorithms)
            {
                var root = Normalize(folder);
                lock (_gate)
                {
                    if (root.Length > 0 && !_directories.Contains(root))
                        return (false, "");

                    var prefix = root.Length == 0 ? "" : root + "/";
                    var entries = new List<object>();

                    foreach (var dir in _directories.OrderBy(d => d, StringComparer.Ordinal))
                    {
                        if (dir.Length == 0 || dir == root) continue;
                        if (prefix.Length > 0 && !dir.StartsWith(prefix, StringComparison.Ordinal)) continue;
                        var relative = prefix.Length == 0 ? dir : dir[prefix.Length..];
                        entries.Add(new
                        {
                            Path = relative,
                            Size = -1L,
                            ModTime = FixedModTime,
                            IsDir = true,
                            Hashes = (Dictionary<string, string>?)null,
                            MimeType = "inode/directory",
                            ID = provider == "drive" ? _googleFolderIds.GetValueOrDefault(dir) : null
                        });
                    }

                    foreach (var file in _files.OrderBy(f => f.Path, StringComparer.Ordinal))
                    {
                        if (IsStagingPath(file.Path)) continue;
                        if (prefix.Length > 0 && !file.Path.StartsWith(prefix, StringComparison.Ordinal)) continue;
                        var relative = prefix.Length == 0 ? file.Path : file.Path[prefix.Length..];
                        var hashes = _listingHashOverrides.TryGetValue(file.Path, out var overridden)
                            ? overridden
                            : ComputeHashes(file.Bytes, hashAlgorithms);
                        entries.Add(new
                        {
                            Path = relative,
                            Size = (long)file.Bytes.Length,
                            ModTime = file.ModifiedUtc,
                            IsDir = false,
                            Hashes = hashes,
                            MimeType = "application/octet-stream",
                            ID = provider == "drive" ? file.Id : null
                        });
                    }

                    return (true, JsonSerializer.Serialize(entries));
                }
            }

            public static Dictionary<string, string> ComputeHashes(byte[] bytes, IEnumerable<string> algorithms)
            {
                var result = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var algorithm in algorithms)
                {
                    if (algorithm.Equals("md5", StringComparison.OrdinalIgnoreCase))
                        result["md5"] = Convert.ToHexString(MD5.HashData(bytes)).ToLowerInvariant();
                    else if (algorithm.Equals("sha256", StringComparison.OrdinalIgnoreCase))
                        result["sha256"] = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
                }
                return result;
            }

            private void EnsureAncestorsLocked(string path)
            {
                var current = ParentOf(path);
                var stack = new Stack<string>();
                while (current.Length > 0 && !_directories.Contains(current))
                {
                    stack.Push(current);
                    current = ParentOf(current);
                }
                while (stack.TryPop(out var dir))
                {
                    _directories.Add(dir);
                    var id = $"gd-dir-{++_idCounter:D4}";
                    _googleFolderIds[dir] = id;
                    _googleIdToPath[id] = dir;
                }
            }

            private static bool IsStagingPath(string path) =>
                NameOf(path).StartsWith(".drivemover-", StringComparison.Ordinal) &&
                NameOf(path).EndsWith(".partial", StringComparison.Ordinal);

            private static string StripYandexPrefix(string diskPath)
            {
                if (diskPath.StartsWith("disk:/", StringComparison.Ordinal)) return Normalize(diskPath["disk:/".Length..]);
                if (diskPath.StartsWith("app:/", StringComparison.Ordinal)) return Normalize(diskPath["app:/".Length..]);
                throw new InvalidOperationException($"Unexpected Yandex path '{diskPath}'.");
            }

            private static string Normalize(string path) => path.Trim('/');
            private static string ParentOf(string path) => path.Contains('/') ? path[..path.LastIndexOf('/')] : "";
            private static string NameOf(string path) => path.Contains('/') ? path[(path.LastIndexOf('/') + 1)..] : path;
        }

        public sealed record CloudFileObject(string Id, string Path, string Name, string ParentId, byte[] Bytes, DateTime ModifiedUtc);

        public sealed class ResumableSession(string id, string name, string parentId, long totalLength, DateTime? modifiedUtc)
        {
            public string Id { get; } = id;
            public string Name { get; } = name;
            public string ParentId { get; } = parentId;
            public long TotalLength { get; } = totalLength;
            public DateTime? ModifiedUtc { get; } = modifiedUtc;
            public MemoryStream Buffer { get; } = new();
        }

        private sealed class SandboxRunner(SandboxCloudHarness owner) : IRcloneRunner
        {
            public Task<RcloneResponse> RunAsync(IReadOnlyList<string> args, CancellationToken token,
                string? input = null, Action<long>? transferred = null)
            {
                token.ThrowIfCancellationRequested();
                switch (args[0])
                {
                    case "config" when args.Count > 1 && args[1] == "dump":
                        return Task.FromResult(new RcloneResponse(0, owner.DumpConfigJson(), RcloneFailure.None));
                    case "about":
                    {
                        var remote = args[1].Split(':', 2)[0];
                        owner.PerformRefresh(remote);
                        return Task.FromResult(new RcloneResponse(0, """{"free":10737418240}""", RcloneFailure.None));
                    }
                    case "lsjson":
                    {
                        var parts = args[1].Split(':', 2);
                        owner.PerformRefresh(parts[0]);
                        return Task.FromResult(new RcloneResponse(0, "[]", RcloneFailure.None));
                    }
                    default:
                        throw new InvalidOperationException($"Unexpected mutable Rclone command '{string.Join(' ', args)}'.");
                }
            }

            public IRcloneRunner WithSnapshot(RcloneReadSnapshot snapshot) => new BoundSandboxRunner(owner, snapshot);

            public Task ReadFileAsync(RemoteLocation source, Func<Stream, CancellationToken, Task> consume, CancellationToken token) =>
                throw new InvalidOperationException("Direct reads must use an account-bound snapshot.");

            private sealed class BoundSandboxRunner(SandboxCloudHarness owner, RcloneReadSnapshot snapshot) : IRcloneRunner
            {
                public IRcloneRunner WithSnapshot(RcloneReadSnapshot next) =>
                    throw new InvalidOperationException("Snapshot is already bound.");

                public Task<RcloneResponse> RunAsync(IReadOnlyList<string> args, CancellationToken token,
                    string? input = null, Action<long>? transferred = null)
                {
                    token.ThrowIfCancellationRequested();
                    if (!ValidateBoundToken())
                        return Task.FromResult(new RcloneResponse(1, "401 Unauthorized", RcloneFailure.Authentication));

                    var parts = args[1].Split(':', 2);
                    Assert.Equal(snapshot.Name, parts[0]);
                    var store = snapshot.Name == "google" ? owner.Google : owner.Yandex;

                    switch (args[0])
                    {
                        case "about":
                            return Task.FromResult(new RcloneResponse(0, """{"free":10737418240}""", RcloneFailure.None));
                        case "lsjson":
                        {
                            var (exists, json) = store.ListJson(parts[1], owner.HashAlgorithms);
                            return Task.FromResult(exists
                                ? new RcloneResponse(0, json, RcloneFailure.None)
                                : new RcloneResponse(3, "", RcloneFailure.Missing));
                        }
                        default:
                            throw new InvalidOperationException($"Unexpected bound Rclone command '{args[0]}'.");
                    }
                }

                public async Task ReadFileAsync(RemoteLocation source, Func<Stream, CancellationToken, Task> consume, CancellationToken token)
                {
                    token.ThrowIfCancellationRequested();
                    Assert.Equal(snapshot.Name, source.Name);
                    if (!ValidateBoundToken())
                        throw new RcloneException(RcloneFailure.Authentication);

                    var store = snapshot.Name == "google" ? owner.Google : owner.Yandex;
                    var payload = store.DownloadByPath(source.Folder);
                    owner.OnPayloadInFlight?.Invoke();
                    using var stream = new MemoryStream(payload, writable: false);
                    await consume(stream, token);
                }

                private bool ValidateBoundToken()
                {
                    using var oauth = JsonDocument.Parse(snapshot.Options["token"]);
                    if (snapshot.Provider == "drive")
                        Assert.False(oauth.RootElement.TryGetProperty("refresh_token", out _));
                    else if (snapshot.Provider == "yandex")
                        Assert.Equal("\u0000", oauth.RootElement.GetProperty("refresh_token").GetString());

                    var token = oauth.RootElement.GetProperty("access_token").GetString();
                    var auth = snapshot.Name == "google" ? owner.GoogleAuth : owner.YandexAuth;
                    return auth.IsTokenValid(token, out _);
                }
            }
        }

        private sealed class SandboxHttpHandler(SandboxCloudHarness owner) : HttpMessageHandler
        {
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (owner.FaultInjector?.Invoke(request, cancellationToken) is { } injected)
                    return injected;

                var uri = request.RequestUri!;
                if (uri.Host is "www.googleapis.com" or "upload.googleapis.com")
                    return await HandleGoogleAsync(request, cancellationToken);
                if (uri.Host == "cloud-api.yandex.net")
                    return await HandleYandexApiAsync(request, cancellationToken);
                if (uri.Host == "uploader.dst.yandex.net")
                    return await HandleYandexUploadAsync(request, cancellationToken);
                if (uri.Host == "downloader.disk.yandex.ru")
                    return HandleYandexDownload(request);

                throw new InvalidOperationException($"Unexpected sandbox HTTP host '{uri.Host}'.");
            }

            private async Task<HttpResponseMessage> HandleGoogleAsync(HttpRequestMessage request, CancellationToken token)
            {
                Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
                if (!owner.GoogleAuth.IsTokenValid(request.Headers.Authorization?.Parameter, out var accountId))
                    return UnauthorizedZeroDelay();

                var uri = request.RequestUri!;
                var query = ParseQuery(uri);

                if (request.Method == HttpMethod.Get && uri.AbsolutePath == "/drive/v3/about")
                    return Json(new { user = new { permissionId = accountId } });

                if (request.Method == HttpMethod.Get && uri.AbsolutePath == "/drive/v3/files/root")
                    return Json(new { id = "root" });

                if (request.Method == HttpMethod.Get && uri.AbsolutePath == "/drive/v3/files/generateIds")
                {
                    var count = int.Parse(query.GetValueOrDefault("count", "1"), CultureInfo.InvariantCulture);
                    return Json(new { ids = owner.Google.GenerateGoogleIds(count) });
                }

                if (request.Method == HttpMethod.Get && uri.AbsolutePath == "/drive/v3/files")
                {
                    var q = query["q"];
                    var parentMatch = Regex.Match(q, @"'([^']+)'\s+in\s+parents", RegexOptions.CultureInvariant);
                    var parentId = parentMatch.Groups[1].Value;
                    var nameMatch = Regex.Match(q, @"name\s*=\s*'((?:\\'|[^'])*)'", RegexOptions.CultureInvariant);
                    var exactName = nameMatch.Success
                        ? nameMatch.Groups[1].Value.Replace("\\'", "'", StringComparison.Ordinal).Replace("\\\\", "\\", StringComparison.Ordinal)
                        : null;
                    var matches = owner.Google.QueryGoogleChildren(parentId, exactName);
                    return Json(new { files = matches.Select(item => new { id = item.Id, name = item.Name, mimeType = item.MimeType }) });
                }

                if (request.Method == HttpMethod.Get && uri.AbsolutePath.StartsWith("/drive/v3/files/", StringComparison.Ordinal))
                {
                    var id = uri.AbsolutePath["/drive/v3/files/".Length..];
                    if (query.GetValueOrDefault("alt") == "media")
                    {
                        var payload = owner.Google.DownloadByGoogleId(id);
                        if (payload is null) return new HttpResponseMessage(HttpStatusCode.NotFound);
                        owner.OnPayloadInFlight?.Invoke();
                        var content = new ByteArrayContent(payload);
                        content.Headers.ContentLength = payload.Length;
                        return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
                    }

                    var existing = owner.Google.GetGoogleFileById(id);
                    if (existing is null) return new HttpResponseMessage(HttpStatusCode.NotFound);
                    var hashes = InMemoryProviderStore.ComputeHashes(existing.Bytes, owner.HashAlgorithms);
                    return Json(new
                    {
                        id = existing.Id,
                        name = existing.Name,
                        parents = new[] { existing.ParentId },
                        size = existing.Bytes.Length.ToString(CultureInfo.InvariantCulture),
                        md5Checksum = hashes.GetValueOrDefault("md5"),
                        sha256Checksum = hashes.GetValueOrDefault("sha256"),
                        trashed = false
                    });
                }

                if (request.Method == HttpMethod.Post && uri.AbsolutePath == "/drive/v3/files")
                {
                    using var doc = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
                    var root = doc.RootElement;
                    var id = root.GetProperty("id").GetString()!;
                    var name = root.GetProperty("name").GetString()!;
                    var parentId = root.GetProperty("parents")[0].GetString()!;
                    var mimeType = root.GetProperty("mimeType").GetString()!;
                    if (mimeType == "application/vnd.google-apps.folder")
                    {
                        return owner.Google.TryCreateGoogleFolder(id, name, parentId)
                            ? Json(new { id })
                            : new HttpResponseMessage(HttpStatusCode.Conflict);
                    }

                    DateTime? modTime = root.TryGetProperty("modifiedTime", out var mod) ? mod.GetDateTime().ToUniversalTime() : null;
                    if (!owner.Google.TryCommitGoogleFile(id, name, parentId, [], modTime, out var committed))
                        return new HttpResponseMessage(HttpStatusCode.Conflict);
                    owner.RecordUploadedPath(committed);
                    return Json(new { id });
                }

                if (request.Method == HttpMethod.Post && uri.AbsolutePath == "/upload/drive/v3/files")
                {
                    var uploadType = query["uploadType"];
                    if (uploadType == "multipart")
                    {
                        var parts = Assert.IsType<MultipartContent>(request.Content).ToArray();
                        using var meta = JsonDocument.Parse(await parts[0].ReadAsStringAsync(token));
                        var root = meta.RootElement;
                        var id = root.GetProperty("id").GetString()!;
                        var name = root.GetProperty("name").GetString()!;
                        var parentId = root.GetProperty("parents")[0].GetString()!;
                        DateTime? modTime = root.TryGetProperty("modifiedTime", out var mod) ? mod.GetDateTime().ToUniversalTime() : null;
                        var bytes = await parts[1].ReadAsByteArrayAsync(token);
                        owner.OnPayloadInFlight?.Invoke();
                        if (!owner.Google.TryCommitGoogleFile(id, name, parentId, bytes, modTime, out var committed))
                            return new HttpResponseMessage(HttpStatusCode.Conflict);
                        owner.RecordUploadedPath(committed);
                        return Json(new { id });
                    }

                    if (uploadType == "resumable")
                    {
                        using var meta = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
                        var root = meta.RootElement;
                        var id = root.GetProperty("id").GetString()!;
                        var name = root.GetProperty("name").GetString()!;
                        var parentId = root.GetProperty("parents")[0].GetString()!;
                        DateTime? modTime = root.TryGetProperty("modifiedTime", out var mod) ? mod.GetDateTime().ToUniversalTime() : null;
                        var totalLength = long.Parse(request.Headers.GetValues("X-Upload-Content-Length").Single(), CultureInfo.InvariantCulture);
                        var sessionId = owner.Google.CreateResumableSession(id, name, parentId, totalLength, modTime);
                        var initialized = new HttpResponseMessage(HttpStatusCode.OK);
                        initialized.Headers.Location = new Uri($"https://upload.googleapis.com/upload/drive/v3/files?upload_id={sessionId}");
                        return initialized;
                    }
                }

                if (request.Method == HttpMethod.Put && uri.AbsolutePath == "/upload/drive/v3/files")
                {
                    var session = owner.Google.GetResumableSession(query["upload_id"]);
                    var range = request.Content!.Headers.ContentRange ?? throw new InvalidOperationException("Missing Content-Range header.");
                    var chunk = await ReadWithHooksAsync(request.Content, owner, isLargeStream: true, token);
                    Assert.Equal(session.Buffer.Length, range.From);
                    Assert.Equal(session.Buffer.Length + chunk.Length - 1, range.To);
                    Assert.Equal(session.TotalLength, range.Length);
                    await session.Buffer.WriteAsync(chunk, token);

                    if (session.Buffer.Length < session.TotalLength)
                    {
                        var incomplete = new HttpResponseMessage((HttpStatusCode)308);
                        incomplete.Headers.TryAddWithoutValidation("Range", $"bytes=0-{session.Buffer.Length - 1}");
                        return incomplete;
                    }

                    if (!owner.Google.TryCommitGoogleFile(session.Id, session.Name, session.ParentId, session.Buffer.ToArray(), session.ModifiedUtc, out var committed))
                        return new HttpResponseMessage(HttpStatusCode.Conflict);
                    owner.RecordUploadedPath(committed);
                    return Json(new { id = session.Id });
                }

                throw new InvalidOperationException($"Unhandled Google endpoint: {request.Method} {uri}");
            }

            private Task<HttpResponseMessage> HandleYandexApiAsync(HttpRequestMessage request, CancellationToken token)
            {
                _ = token;
                Assert.Equal("OAuth", request.Headers.Authorization?.Scheme);
                if (!owner.YandexAuth.IsTokenValid(request.Headers.Authorization?.Parameter, out var accountId))
                    return Task.FromResult(UnauthorizedZeroDelay());

                var uri = request.RequestUri!;
                var query = ParseQuery(uri);

                if (request.Method == HttpMethod.Get && uri.AbsolutePath == "/v1/disk")
                    return Task.FromResult(Json(new { user = new { uid = accountId }, total_space = 10737418240L, used_space = 1048576L }));

                if (request.Method == HttpMethod.Put && uri.AbsolutePath == "/v1/disk/resources")
                {
                    var created = owner.Yandex.EnsureYandexDirectory(query["path"]);
                    return Task.FromResult(new HttpResponseMessage(created ? HttpStatusCode.Created : HttpStatusCode.Conflict));
                }

                if (request.Method == HttpMethod.Get && uri.AbsolutePath == "/v1/disk/resources")
                {
                    var (kind, file) = owner.Yandex.InspectYandexPath(query["path"]);
                    if (kind is null) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
                    if (kind == "dir") return Task.FromResult(Json(new { type = "dir", resource_id = "synthetic-yandex-dir" }));
                    var hashes = InMemoryProviderStore.ComputeHashes(file!.Bytes, owner.HashAlgorithms);
                    return Task.FromResult(Json(new
                    {
                        type = "file",
                        size = file.Bytes.Length,
                        md5 = hashes.GetValueOrDefault("md5"),
                        sha256 = hashes.GetValueOrDefault("sha256")
                    }));
                }

                if (request.Method == HttpMethod.Get && uri.AbsolutePath == "/v1/disk/resources/upload")
                {
                    Assert.Equal("false", query["overwrite"]);
                    var ticket = owner.Yandex.AllocateYandexUploadTicket(query["path"]);
                    return Task.FromResult(ticket is null
                        ? new HttpResponseMessage(HttpStatusCode.Conflict)
                        : Json(new { href = $"https://uploader.dst.yandex.net/upload/{ticket}" }));
                }

                if (request.Method == HttpMethod.Get && uri.AbsolutePath == "/v1/disk/resources/download")
                {
                    var ticket = owner.Yandex.AllocateYandexDownloadTicket(query["path"]);
                    return Task.FromResult(ticket is null
                        ? new HttpResponseMessage(HttpStatusCode.NotFound)
                        : Json(new { href = $"https://downloader.disk.yandex.ru/download/{ticket}" }));
                }

                if (request.Method == HttpMethod.Post && uri.AbsolutePath == "/v1/disk/resources/move")
                {
                    Assert.Equal("false", query["overwrite"]);
                    var (status, finalPath) = owner.Yandex.MoveYandexFile(query["from"], query["path"]);
                    if (finalPath is not null) owner.RecordUploadedPath(finalPath);
                    return Task.FromResult(new HttpResponseMessage(status));
                }

                throw new InvalidOperationException($"Unhandled Yandex API endpoint: {request.Method} {uri}");
            }

            private async Task<HttpResponseMessage> HandleYandexUploadAsync(HttpRequestMessage request, CancellationToken token)
            {
                Assert.Null(request.Headers.Authorization);
                Assert.Equal(HttpMethod.Put, request.Method);
                var ticket = request.RequestUri!.AbsolutePath["/upload/".Length..];
                var isLarge = (request.Content!.Headers.ContentLength ?? 0) > 1024 * 1024;
                var bytes = await ReadWithHooksAsync(request.Content, owner, isLarge, token);
                owner.Yandex.CommitYandexUploadTicket(ticket, bytes);
                return new HttpResponseMessage(HttpStatusCode.Created);
            }

            private HttpResponseMessage HandleYandexDownload(HttpRequestMessage request)
            {
                Assert.Null(request.Headers.Authorization);
                Assert.Equal(HttpMethod.Get, request.Method);
                var ticket = request.RequestUri!.AbsolutePath["/download/".Length..];
                var payload = owner.Yandex.ConsumeYandexDownloadTicket(ticket);
                owner.OnPayloadInFlight?.Invoke();
                var content = new ByteArrayContent(payload);
                content.Headers.ContentLength = payload.Length;
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
            }

            private static async Task<byte[]> ReadWithHooksAsync(HttpContent content, SandboxCloudHarness owner, bool isLargeStream, CancellationToken token)
            {
                using var collector = new WatchStream(bytesWritten =>
                {
                    owner.OnPayloadInFlight?.Invoke();
                    if (isLargeStream && bytesWritten >= 1024 * 1024)
                        owner.OnLargeUploadSlice?.Invoke();
                });
                await content.CopyToAsync(collector, token);
                return collector.ToArray();
            }

            private static Dictionary<string, string> ParseQuery(Uri uri) => uri.Query.TrimStart('?')
                .Split('&', StringSplitOptions.RemoveEmptyEntries)
                .Select(part => part.Split('=', 2))
                .ToDictionary(part => Uri.UnescapeDataString(part[0]),
                    part => part.Length > 1 ? Uri.UnescapeDataString(part[1]) : "", StringComparer.Ordinal);

            private static HttpResponseMessage Json(object value) => new(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json")
            };
        }

        private sealed class WatchStream(Action<long> onWrite) : MemoryStream
        {
            public override void Write(byte[] buffer, int offset, int count)
            {
                base.Write(buffer, offset, count);
                onWrite(Length);
            }

            public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
            {
                cancellationToken.ThrowIfCancellationRequested();
                base.Write(buffer.Span);
                onWrite(Length);
                return ValueTask.CompletedTask;
            }
        }
    }
}
