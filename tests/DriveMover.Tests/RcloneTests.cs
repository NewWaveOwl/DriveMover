using System.Text.Json;
using DriveMover.Application;
using DriveMover.Domain;
using DriveMover.Engines.Native;
using DriveMover.Engines.Rclone;
using DriveMover.Infrastructure;

namespace DriveMover.Tests;

public sealed class RcloneTests : IDisposable
{
    private readonly string _root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "DriveMover.Tests", Guid.NewGuid().ToString("N"))).FullName;
    private static readonly MigrationRequest Request = new("rclone://yandex/source", "rclone://google/target", 1, true);

    private RcloneTransferEngine Engine(FakeRunner runner)
    {
        var config = Path.Combine(_root, "synthetic.conf");
        File.WriteAllText(config, "");
        return new(runner, new CloudConnections(runner, config), runner);
    }

    [Fact]
    public async Task DirectCloudPlanCopiesOnlyMissingFilesAndVerifiesHashesAndFolders()
    {
        var runner = new FakeRunner();
        var engine = Engine(runner);
        var plan = await engine.PlanAsync(Request);
        Assert.True(plan.CanStart);
        Assert.Equal(2, plan.Files.Count);
        Assert.Equal(1, plan.IdenticalFiles);
        Assert.Equal(3, plan.TransferBytes);
        Assert.DoesNotContain(runner.Commands, command => command[0] is "copy" or "mkdir");

        var result = await engine.ExecutePlanAsync(plan);
        Assert.True(result.ProviderVerified);
        Assert.Equal(2, result.FilesVerified);
        Assert.Empty(result.VerificationIssues!);
        Assert.Contains("extra.txt", runner.Destination.Select(entry => entry.Path));
        Assert.Contains("empty", runner.Destination.Select(entry => entry.Path));
        var copy = Assert.Single(runner.Published);
        Assert.Equal("rclone://yandex/source/new.txt", copy.SourcePath);
        Assert.Equal("rclone://google/target/new.txt", copy.DestinationPath);
        Assert.DoesNotContain(runner.Commands, command => command[0] is "copy" or "delete" or "move" or "sync");
        var resumed = await engine.ExecutePlanAsync(plan);
        Assert.Equal(0, resumed.BytesCopied);
        Assert.Single(runner.Published);
    }

    [Fact]
    public async Task DirectCloudHonorsReviewedBufferAndResourceLimits()
    {
        var runner = new FakeRunner();
        var engine = Engine(runner);
        var request = Request with { BufferMiB = 64, ParallelTransfers = 4, MemoryBudgetMiB = 512 };
        var plan = await engine.PlanAsync(request);
        Assert.Equal(4, plan.EffectiveParallelTransfers);
        Assert.True(plan.Request.ZeroLocalFileCopies);
        var result = await engine.ExecutePlanAsync(plan);
        Assert.True(result.ProviderVerified);
        Assert.Equal(64, runner.LastChunkMiB);
        Assert.True(runner.LastDoubleBuffered);
        Assert.Single(runner.Published);

        var constrained = await engine.PlanAsync(request with { BufferMiB = 256, ParallelTransfers = 16 });
        Assert.Equal(2, constrained.EffectiveParallelTransfers);
        Assert.False(MigrationRouter.UsesDoubleBuffering(constrained.Request));
        Assert.Throws<ArgumentOutOfRangeException>(() => MigrationRouter.ValidateResources(request with { BufferMiB = 257 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => MigrationRouter.ValidateResources(request with { MemoryBudgetMiB = 32 }));
    }

    [Fact]
    public async Task DirectCloudReportsScanComparisonFolderAndVerificationProgress()
    {
        var runner = new FakeRunner();
        var engine = Engine(runner);
        var plan = await engine.PlanAsync(Request);
        Assert.Equal(3, plan.SourceListingEntries);
        Assert.Equal(2, plan.DestinationListingEntries);
        Assert.Equal(4, plan.ProjectedDestinationListingEntries);
        var samples = new List<MigrationProgress>();
        var result = await engine.ExecutePlanAsync(plan, new InlineProgress(samples.Add));
        Assert.True(result.ProviderVerified);
        Assert.Contains(samples, sample => sample.Phase == MigrationPhase.Scanning &&
            sample.Inspection is { Stage: MigrationInspectionStage.ListingSource, Processed: 3, Total: null, EstimatedTotal: 3 } && sample.TransferredBytes == 0);
        Assert.Contains(samples, sample => sample.Phase == MigrationPhase.Scanning &&
            sample.Inspection is { Stage: MigrationInspectionStage.ListingDestination, Processed: 2, Total: null, EstimatedTotal: 2 });
        Assert.Contains(samples, sample => sample.Inspection is { Stage: MigrationInspectionStage.CheckingEntries, Processed: 3, Total: 3 });
        Assert.Contains(samples, sample => sample.Inspection is { Stage: MigrationInspectionStage.PreparingFolders, Processed: 2, Total: 2 });
        Assert.Contains(samples, sample => sample.Phase == MigrationPhase.Copying && sample.Inspection is null);
        Assert.Contains(samples, sample => sample.Phase == MigrationPhase.Verifying &&
            sample.Inspection is { Stage: MigrationInspectionStage.VerifyingFiles, Processed: 2, Total: 2 } && sample.VerifiedFiles == 2);
        Assert.Contains(samples, sample => sample.Inspection is { Stage: MigrationInspectionStage.VerifyingFolders, Processed: 1, Total: 1 });
        Assert.Equal(MigrationPhase.Completed, samples[^1].Phase);
        Assert.Null(samples[^1].Inspection);
    }

    [Fact]
    public async Task ReportsHashMismatchAndNeverReplacesExistingFile()
    {
        var runner = new FakeRunner { WrongCopiedHash = true };
        var engine = Engine(runner);
        var plan = await engine.PlanAsync(Request);
        var samples = new List<MigrationProgress>();
        var result = await engine.ExecutePlanAsync(plan, new InlineProgress(samples.Add));
        Assert.Equal(1, result.FilesVerified);
        Assert.Contains(samples, sample => sample.Inspection is { Stage: MigrationInspectionStage.VerifyingFiles, Processed: 2, Total: 2 }
            && sample.VerifiedFiles == 1);
        Assert.Single(result.VerificationIssues!);
        var later = await engine.PlanAsync(Request);
        Assert.False(later.CanStart);
        Assert.Equal(1, later.Conflicts);
    }

    [Fact]
    public async Task DirectWorkerPauseAndStopPreserveExistingFilesAndRetryReviewedPlan()
    {
        var runner = new FakeRunner { BlockPublication = true };
        var engine = Engine(runner);
        var plan = await engine.PlanAsync(Request);
        var runtime = new AppRuntime(Path.Combine(_root, "state"));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var host = new WorkerHost(runtime, new MigrationRouter([engine])).RunAsync(timeout.Token);
        var worker = runtime.Worker;
        async Task<JobSummary> Wait(Guid id, JobState expected)
        {
            while (true)
            {
                var job = await worker.GetSummaryAsync(id, timeout.Token);
                if (job.State == expected) return job;
                await Task.Delay(25, timeout.Token);
            }
        }
        try
        {
            var id = await worker.SubmitAsync(plan, timeout.Token);
            await runner.PublicationStarted.Task.WaitAsync(timeout.Token);
            await worker.PauseAsync(id, timeout.Token);
            await Wait(id, JobState.Paused);
            await worker.PauseAsync(id, timeout.Token);
            Assert.Empty(runner.Published);
            Assert.Contains(runner.Destination, entry => entry.Path == "extra.txt");
            await worker.CancelAsync(id, true, timeout.Token);
            await worker.CancelAsync(id, true, timeout.Token);
            await Wait(id, JobState.Stopped);
            runner.BlockPublication = false;
            await Assert.ThrowsAsync<IOException>(() => worker.ResumeWithBufferAsync(id, 257, timeout.Token));
            await worker.ResumeWithBufferAsync(id, 128, timeout.Token);
            var verified = await Wait(id, JobState.Verified);
            Assert.Equal(2, verified.Result!.FilesVerified);
            Assert.Equal(128, verified.Request.BufferMiB);
            Assert.Equal(128, runner.LastChunkMiB);
            var tunedPlan = await worker.GetPlanAsync(id, timeout.Token);
            Assert.Equal(plan.Files.Select(file => file.RelativePath), tunedPlan.Files.Select(file => file.RelativePath));
            Assert.Equal(plan.SourceAccountBinding, tunedPlan.SourceAccountBinding);
            Assert.Equal(plan.DestinationAccountBinding, tunedPlan.DestinationAccountBinding);
            Assert.Single(runner.Published);
            await worker.VerifyAsync(id, timeout.Token);
            var verifiedAgain = await Wait(id, JobState.Verified);
            Assert.Equal(3, verifiedAgain.Attempt);
            Assert.Single(runner.Published);
        }
        finally
        {
            await timeout.CancelAsync();
            try { await host; } catch (OperationCanceledException) { }
        }
    }

    [Fact]
    public async Task ConcurrentGoogleDuplicateIsPreservedAndReportedUnverified()
    {
        var runner = new FakeRunner { DuplicateAfterPublication = true };
        var result = await Engine(runner).CopyAsync(Request);
        Assert.Contains(result.VerificationIssues!, issue => issue.Path == "new.txt" && issue.IsBlocking);
        Assert.Equal(0, result.FilesVerified);
        Assert.Equal(2, runner.Destination.Count(entry => entry.Path == "new.txt"));
        Assert.DoesNotContain(runner.Commands, command => command[0] is "copy" or "delete" or "move" or "sync");
    }

    [Fact]
    public async Task AgentBoundPreflightRejectsChangedAccountsBeforeListingAnyFiles()
    {
        var runner = new FakeRunner();
        var engine = Engine(runner);
        var request = Request with { ZeroLocalFileCopies = true };
        await Assert.ThrowsAsync<IOException>(() => engine.PlanBoundAsync(request, "different-source", runner.AccountBinding));
        await Assert.ThrowsAsync<IOException>(() => engine.PlanBoundAsync(request, runner.SourceBinding, "different-target"));
        Assert.DoesNotContain(runner.Commands, command => command[0] == "lsjson");
        var reviewed = await engine.PlanBoundAsync(request, runner.SourceBinding, runner.AccountBinding);
        Assert.True(reviewed.CanStart);
        Assert.Equal(runner.SourceBinding, reviewed.SourceAccountBinding);
        Assert.Equal(runner.AccountBinding, reviewed.DestinationAccountBinding);
        Assert.Empty(runner.Published);
    }

    [Fact]
    public async Task ReviewedPlanCannotPublishAfterDestinationAccountChangesOrWithoutBinding()
    {
        var runner = new FakeRunner();
        var engine = Engine(runner);
        var plan = await engine.PlanAsync(Request);
        Assert.NotNull(plan.DestinationAccountBinding);
        Assert.NotNull(plan.SourceAccountBinding);
        await Assert.ThrowsAsync<IOException>(() => engine.ExecutePlanAsync(plan with { DestinationAccountBinding = null }));
        await Assert.ThrowsAsync<IOException>(() => engine.ExecutePlanAsync(plan with { SourceAccountBinding = null }));
        runner.AccountBinding = "different-synthetic-account";
        var error = await Assert.ThrowsAsync<IOException>(() => engine.ExecutePlanAsync(plan));
        Assert.Contains("account or root changed", error.Message);
        Assert.Empty(runner.Published);
        Assert.DoesNotContain(runner.Commands, command => command[0] == "mkdir");
    }

    [Fact]
    public async Task ReviewedPlanCannotReadChangedSourceAccount()
    {
        var runner = new FakeRunner();
        var engine = Engine(runner);
        var plan = await engine.PlanAsync(Request);
        runner.SourceBinding = "different-source-account";
        await Assert.ThrowsAsync<IOException>(() => engine.ExecutePlanAsync(plan));
        Assert.Empty(runner.Published);
        Assert.DoesNotContain(runner.Commands, command => command[0] == "mkdir");
    }

    [Theory]
    [InlineData(null)]
    [InlineData(0)]
    [InlineData(5)]
    public async Task UnsupportedProviderDocumentsBlockPlan(int? minimumBytes)
    {
        var runner = new FakeRunner();
        runner.Source.Add(new FakeEntry("doc.gdoc", -1, false, null, "application/vnd.google-apps.document"));
        var plan = await Engine(runner).PlanAsync(Request with { Filter = new(MinimumBytes: minimumBytes) });
        Assert.False(plan.CanStart);
        Assert.Contains(plan.Issues, issue => issue.Path == "doc.gdoc" && issue.IsBlocking);
    }

    [Fact]
    public async Task ProviderPublicationRetriesAndQuotaStops()
    {
        var runner = new FakeRunner { Failures = new Queue<RcloneFailure>([RcloneFailure.RateLimited]) };
        var result = await Engine(runner).CopyAsync(Request);
        Assert.Equal(2, result.FilesVerified);
        Assert.Equal(2, runner.PublicationAttempts);
        var quota = new FakeRunner { Failures = new Queue<RcloneFailure>([RcloneFailure.Quota]) };
        var ex = await Assert.ThrowsAsync<RcloneException>(() => Engine(quota).CopyAsync(Request));
        Assert.Equal(RcloneFailure.Quota, ex.Failure);
        Assert.Equal(1, quota.PublicationAttempts);
    }

    [Fact]
    public void StrictRoutingRefusesMountedMixedAndNativeCloudRoutes()
    {
        var router = new MigrationRouter([new NativeTransferEngine(), Engine(new FakeRunner())]);
        Assert.Equal(EnginePreference.Rclone, router.Select(Request).Kind);
        Assert.Throws<NotSupportedException>(() => router.Select(Request with { SourcePath = "G:/mounted" }));
        Assert.Throws<NotSupportedException>(() => router.Select(Request with { Engine = EnginePreference.Native }));
        Assert.Throws<ArgumentException>(() => RemoteLocation.Parse("rclone://remote/../escape"));
        Assert.Throws<ArgumentException>(() => RemoteLocation.Parse("rclone://c/synthetic"));
        Assert.Throws<ArgumentException>(() => new RemoteLocation("C", "synthetic").Argument);
    }

    [Fact]
    public void ConfigInspectionReturnsNamesAndScopesWithoutTokensAndRejectsUnsafeBackends()
    {
        var connections = CloudConnections.ReadConnections("""
            {"google":{"type":"drive","scope":"drive.readonly","token":"synthetic-secret"},"yd":{"type":"yandex","token":"synthetic"}}
            """);
        Assert.Equal(2, connections.Count);
        Assert.DoesNotContain("synthetic", JsonSerializer.Serialize(connections));
        Assert.Throws<IOException>(() => CloudConnections.ReadConnections("""{"bad":{"type":"local"}}"""));
        Assert.Throws<IOException>(() => CloudConnections.ReadConnections("""{"bad":{"type":"drive","token_url":"https://example.invalid"}}"""));
        Assert.Throws<IOException>(() => CloudConnections.ReadConnections("""{"c":{"type":"drive"}}"""));
    }

    [Fact]
    public async Task ProvisioningRefusesTamperedReleaseArchive()
    {
        var archive = Path.Combine(_root, "fake.zip");
        await File.WriteAllTextAsync(archive, "synthetic invalid archive");
        var provisioner = new RcloneProvisioner(_root);
        await Assert.ThrowsAsync<IOException>(() => provisioner.InstallAsync(archive));
        Assert.False(provisioner.IsInstalled);
    }

    [Fact]
    public async Task PinnedWindowsRcloneCannotUseDriveLetterRemotesThroughDriveMover()
    {
        if (!OperatingSystem.IsWindows()) return;
        var provisioner = new RcloneProvisioner(_root);
        await provisioner.InstallAsync();
        var letter = Path.GetPathRoot(_root)![0].ToString().ToLowerInvariant();
        var fixture = Path.Combine(_root, "fixture");
        Directory.CreateDirectory(fixture);
        await File.WriteAllTextAsync(Path.Combine(fixture, "synthetic.txt"), "test");
        var unsafeConfig = Path.Combine(_root, "unsafe.conf");
        await File.WriteAllTextAsync(unsafeConfig, $"[{letter}]\ntype = drive\nscope = drive.readonly\n");
        var raw = new RcloneProcess(provisioner, unsafeConfig);
        // This deliberately demonstrates the ambiguity using only an isolated synthetic local directory.
        var local = await raw.RunAsync(["lsjson", letter + ":" + fixture[2..].Replace('\\', '/')], CancellationToken.None);
        local.RequireSuccess();
        Assert.Contains("synthetic.txt", local.Output);
        var config = Path.Combine(_root, "managed.conf");
        var connections = new CloudConnections(new RcloneProcess(provisioner, config), config);
        await Assert.ThrowsAsync<IOException>(() => connections.ImportAsync(unsafeConfig));
        Assert.False(File.Exists(config));
        await Assert.ThrowsAsync<ArgumentException>(() => connections.ConnectAsync(letter, "drive", "drive.readonly"));
        await Assert.ThrowsAsync<ArgumentException>(() => connections.TestAsync(letter));
        Assert.Throws<ArgumentException>(() => RemoteLocation.Parse($"rclone://{letter}/fixture"));

        // Exercise the real binary's streaming stdout and authenticated RC process lifetime.
        // A test-only local backend is deliberately never imported into DriveMover.
        var localTestConfig = Path.Combine(_root, "local-test-only.conf");
        await File.WriteAllTextAsync(localTestConfig, "[syntheticlocal]\ntype = local\n");
        var streamRunner = new RcloneProcess(provisioner, localTestConfig);
        var synthetic = new RemoteLocation("syntheticlocal", Path.Combine(fixture, "synthetic.txt").Replace('\\', '/'));
        using var streamed = new MemoryStream();
        await streamRunner.ReadFileAsync(synthetic, (stream, token) => stream.CopyToAsync(streamed, token), CancellationToken.None);
        Assert.Equal("test", System.Text.Encoding.UTF8.GetString(streamed.ToArray()));
    }

    [Fact]
    public async Task MissingSourcePreservesRcloneFailure()
    {
        if (!OperatingSystem.IsWindows()) return;
        var p = new RcloneProvisioner(_root);
        await p.InstallAsync();
        var config = Path.Combine(_root, "synthetic.conf");
        File.WriteAllText(config, "[syntheticlocal]\ntype = local\n");
        var runner = new RcloneProcess(p, config);
        var source = new RemoteLocation("syntheticlocal", Path.Combine(_root, "missing", "file.txt").Replace('\\', '/'));
        var baseline = await runner.RunAsync(["cat", source.Argument], default);
        Assert.NotEqual(0, baseline.ExitCode);
        var error = await Assert.ThrowsAsync<RcloneException>(() => runner.ReadFileAsync(source, async (stream, ct) => await stream.ReadExactlyAsync(new byte[256], ct), default));
        Assert.Equal(baseline.Failure, error.Failure);
        var missingRoot = new RemoteLocation("syntheticlocal", Path.Combine(_root, "missing").Replace('\\', '/'));
        string[] listArgs = ["lsjson", missingRoot.Argument, "--recursive", "--hash"];
        var baselineListing = await runner.RunAsync(listArgs, default);
        var failedListing = await runner.ListAsync<JsonElement>(listArgs, default);
        Assert.NotEqual(0, baselineListing.ExitCode);
        Assert.Equal(baselineListing.Failure, failedListing.Response.Failure);
        Assert.Empty(failedListing.Entries);
        var shortFile = Path.Combine(_root, "short.txt");
        await File.WriteAllTextAsync(shortFile, "short");
        var shorter = new RemoteLocation("syntheticlocal", shortFile.Replace('\\', '/'));
        await Assert.ThrowsAsync<EndOfStreamException>(() => runner.ReadFileAsync(shorter,
            async (stream, ct) => await stream.ReadExactlyAsync(new byte[256], ct), default));
    }

    [Fact]
    public async Task PinnedRcloneSnapshotReadsOnlyTheCapturedConfiguration()
    {
        var provisioner = new RcloneProvisioner(_root);
        await provisioner.InstallAsync();
        var first = Directory.CreateDirectory(Path.Combine(_root, "reviewed-source"));
        var second = Directory.CreateDirectory(Path.Combine(_root, "changed-source"));
        await File.WriteAllTextAsync(Path.Combine(first.FullName, "file.txt"), "AAA");
        await File.WriteAllTextAsync(Path.Combine(first.FullName, "second file.txt"), "CCC");
        await File.WriteAllTextAsync(Path.Combine(second.FullName, "file.txt"), "BBB");
        var config = Path.Combine(_root, "dedicated-test.conf");
        var remote = new RemoteLocation("syntheticremote", "file.txt");
        // Only the test harness uses a local alias. Production imports and plans allow only
        // the two supported cloud backends. This exercises the actual binary without accounts.
        await File.WriteAllTextAsync(config, $"[syntheticremote]\ntype = alias\nremote = {first.FullName.Replace('\\', '/')}\n");
        var live = new RcloneProcess(provisioner, config);
        var snapshot = new RcloneReadSnapshot(remote.Name, new Dictionary<string, string>
        {
            ["type"] = "alias", ["remote"] = first.FullName.Replace('\\', '/')
        });
        var bound = live.WithSnapshot(snapshot);
        await File.WriteAllTextAsync(config, $"[syntheticremote]\ntype = alias\nremote = {second.FullName.Replace('\\', '/')}\n");
        var raw = await live.RunAsync(["cat", remote.Argument], default);
        raw.RequireSuccess();
        Assert.Equal("BBB", raw.Output);
        using var streamed = new MemoryStream();
        await bound.ReadFileAsync(remote, (stream, token) => stream.CopyToAsync(streamed, token), default);
        Assert.Equal("AAA", System.Text.Encoding.UTF8.GetString(streamed.ToArray()));
        var listing = await bound.RunAsync(["lsjson", remote.Name + ":", "--recursive", "--hash"], default);
        listing.RequireSuccess();
        var counts = new List<int>();
        var incremental = await bound.ListAsync<JsonElement>(["lsjson", remote.Name + ":", "--recursive", "--hash"], default, counts.Add);
        incremental.Response.RequireSuccess();
        Assert.Equal([1, 2], counts);
        var expectedEntries = JsonSerializer.Deserialize<JsonElement[]>(listing.Output)!.OrderBy(entry => entry.GetProperty("Path").GetString()).ToArray();
        var actualEntries = incremental.Entries.OrderBy(entry => entry.GetProperty("Path").GetString()).ToArray();
        Assert.Equal(new[] { "file.txt", "second file.txt" }, actualEntries.Select(entry => entry.GetProperty("Path").GetString()));
        Assert.All(expectedEntries.Zip(actualEntries), pair => Assert.True(JsonElement.DeepEquals(pair.First, pair.Second)));
        var hash = Convert.ToHexString(System.Security.Cryptography.MD5.HashData(System.Text.Encoding.UTF8.GetBytes("AAA")));
        Assert.Contains(hash, listing.Output, StringComparison.OrdinalIgnoreCase);
        await Assert.ThrowsAsync<IOException>(() => bound.RunAsync(["mkdir", remote.Name + ":new"], default));
        await Assert.ThrowsAsync<IOException>(() => bound.RunAsync(["lsjson", remote.Name + ":", "--config", config], default));

        var yandexConfig = Path.Combine(_root, "numeric-yandex.conf");
        await File.WriteAllTextAsync(yandexConfig, "[syntheticyandex]\ntype = yandex\napp_folder = 1\ntoken = {\"access_token\":\"synthetic-only\"}\n");
        var yandexRunner = new RcloneProcess(provisioner, yandexConfig);
        var connections = new CloudConnections(yandexRunner, yandexConfig);
        var connection = await connections.RequireAsync("syntheticyandex", default);
        var access = await connections.AccessAsync(connection, default);
        Assert.True(access.AppFolder);
        Assert.Equal("true", access.ReadSnapshot(connection).Options["app_folder"]);
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        // Windows can keep a recently executed test binary locked briefly after process exit.
        for (var attempt = 0; ; attempt++)
        {
            if (!Directory.Exists(_root)) return;
            try { Directory.Delete(_root, true); return; }
            catch (IOException) when (attempt < 10) { Thread.Sleep(200); }
            catch (UnauthorizedAccessException) when (attempt < 10) { Thread.Sleep(200); }
        }
    }

    [Fact]
    public async Task ReviewCloudPreflightUsesSavedApiLimit()
    {
        var runner = new FakeRunner();
        await Engine(runner).PlanAsync(Request with { ApiRequestsPerSecond = 2 });
        Assert.NotEmpty(runner.ListingRates);
        Assert.All(runner.ListingRates, rate => Assert.Equal(2, rate));
    }

    [Fact]
    public void YandexBoundReadHasNoncredentialRefreshSentinel()
    {
        var access = new CloudAccess("synthetic-access", "OAuth", "", "", false, "", "", DateTimeOffset.UtcNow.AddHours(1));
        using var yandex = JsonDocument.Parse(access.ReadSnapshot(new("yandex", "yandex", "")).Options["token"]);
        Assert.Equal("\u0000", yandex.RootElement.GetProperty("refresh_token").GetString());
        Assert.Equal("synthetic-access", yandex.RootElement.GetProperty("access_token").GetString());
        using var google = JsonDocument.Parse(access.ReadSnapshot(new("google", "drive", "drive.readonly")).Options["token"]);
        Assert.False(google.RootElement.TryGetProperty("refresh_token", out _));
    }

    [Fact]
    public async Task ReviewEmptyCloudRootCannotVerifyWhenDestinationIsMissing()
    {
        var runner = new FakeRunner();
        runner.Source.Clear();
        runner.Destination.Clear();
        var engine = Engine(runner);
        var plan = await engine.PlanAsync(Request);
        Assert.True(plan.CanStart);
        var copied = await engine.ExecutePlanAsync(plan);
        Assert.Empty(copied.VerificationIssues!);
        var verified = await engine.VerifyPlanAsync(plan);
        Assert.Empty(verified.VerificationIssues!);
        runner.MissingTargetRoot = true;
        var result = await engine.VerifyPlanAsync(plan);
        var issue = Assert.Single(result.VerificationIssues!);
        Assert.True(issue.IsBlocking);
        Assert.Equal(plan.Request.DestinationPath, issue.Path);
        Assert.Contains("destination root is missing", issue.Message);
        Assert.Empty(runner.Published);
    }

    [Fact]
    public async Task FailedCloudRecheckCannotReportPriorAttemptAsVerified()
    {
        var runner = new FakeRunner();
        var engine = Engine(runner);
        var plan = await engine.PlanAsync(Request);
        var runtime = new AppRuntime(Path.Combine(_root, "state"));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var host = new WorkerHost(runtime, new MigrationRouter([engine])).RunAsync(timeout.Token);
        var worker = runtime.Worker;
        async Task<JobSummary> WaitForCompletion(Guid id)
        {
            while (true)
            {
                var job = await worker.GetSummaryAsync(id, timeout.Token);
                if (job.State is not (JobState.Running or JobState.Queued)) return job;
                await Task.Delay(25, timeout.Token);
            }
        }
        try
        {
            var id = await worker.SubmitAsync(plan, timeout.Token);
            var copied = await WaitForCompletion(id);
            Assert.Equal(JobState.Verified, copied.State);
            Assert.Equal(2, copied.Result!.FilesVerified);
            Assert.Equal(3L, copied.LastCopyBytes);
            var originalBinding = runner.AccountBinding;
            runner.AccountBinding = "different-synthetic-account";
            await worker.VerifyAsync(id, timeout.Token);
            var failed = await WaitForCompletion(id);
            Assert.Equal(JobState.Failed, failed.State);
            Assert.Equal(2, failed.Attempt);
            Assert.Equal(0, failed.Progress.VerifiedFiles);
            Assert.Null(failed.Result);
            Assert.Null(await worker.GetResultAsync(id, true, timeout.Token));
            Assert.Equal(3L, failed.LastCopyBytes);
            var path = Path.Combine(_root, "failed-recheck.json");
            await MigrationReports.ExportAsync(worker, id, path, false, timeout.Token);
            using var report = JsonDocument.Parse(await File.ReadAllTextAsync(path, timeout.Token));
            var row = report.RootElement;
            Assert.Equal((0, 0L, 1), (row.GetProperty("VerifiedFiles").GetInt32(),
                row.GetProperty("VerifiedBytes").GetInt64(), row.GetProperty("Telemetry").GetProperty("ErrorCount").GetInt32()));
            Assert.Equal(3L, row.GetProperty("LastCopyBytes").GetInt64());
            Assert.Equal(1, row.GetProperty("ErrorCount").GetInt32());
            Assert.Equal(0L, row.GetProperty("SentBytes").GetInt64());
            var csv = Path.Combine(_root, "failed-recheck.csv");
            await MigrationReports.ExportAsync(worker, id, csv, true, timeout.Token);
            var fields = (await File.ReadAllLinesAsync(csv, timeout.Token))[1].Split(',');
            Assert.Equal("\"0\"", fields[5]);
            Assert.Equal("\"0\"", fields[6]);
            Assert.Equal("\"3\"", fields[^2]);
            Assert.Equal("\"1\"", fields[^1]);
            runner.AccountBinding = originalBinding;
            await worker.VerifyAsync(id, timeout.Token);
            var checkedAgain = await WaitForCompletion(id);
            Assert.Equal(JobState.Verified, checkedAgain.State);
            Assert.Equal(0L, checkedAgain.Result!.BytesCopied);
            Assert.Equal(2, checkedAgain.Result.FilesVerified);
            Assert.Equal(3L, checkedAgain.LastCopyBytes);
            Assert.Single(runner.Published);
        }
        finally
        {
            await timeout.CancelAsync();
            try { await host; } catch (OperationCanceledException) { }
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        }
    }

    private sealed class InlineProgress(Action<MigrationProgress> report) : IProgress<MigrationProgress>
    {
        public void Report(MigrationProgress value) => report(value);
    }

    private sealed record FakeEntry(string Path, long Size, bool IsDir, Dictionary<string, string>? Hashes, string? MimeType = null)
    {
        public DateTime ModTime => new(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    }

    private sealed class FakeRunner : IRcloneRunner, ICloudPublisher
    {
        private static FakeEntry File(string path, string hash) => new(path, 3, false, new() { ["md5"] = hash });
        public List<FakeEntry> Source { get; } = [File("new.txt", "newhash"), File("same.txt", "samehash"), new("empty", -1, true, null)];
        public List<FakeEntry> Destination { get; } = [File("same.txt", "samehash"), File("extra.txt", "extra")];
        public List<string[]> Commands { get; } = [];
        public List<PlannedFile> Published { get; } = [];
        public int LastChunkMiB { get; private set; }
        public bool LastDoubleBuffered { get; private set; }
        public int PublicationAttempts { get; private set; }
        public bool WrongCopiedHash { get; init; }
        public bool DuplicateAfterPublication { get; init; }
        public Queue<RcloneFailure> Failures { get; init; } = new();
        public string AccountBinding { get; set; } = "reviewed-synthetic-account";
        public string SourceBinding { get; set; } = "reviewed-synthetic-source";
        public List<int> ListingRates { get; } = [];
        public bool MissingTargetRoot { get; set; }
        public bool BlockPublication { get; set; }
        public TaskCompletionSource PublicationStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<RcloneResponse> RunAsync(IReadOnlyList<string> args, CancellationToken token, string? input = null, Action<long>? transferred = null)
        {
            token.ThrowIfCancellationRequested();
            Commands.Add(args.ToArray());
            string output = "";
            switch (args[0])
            {
                case "config":
                    output = """{"yandex":{"type":"yandex"},"google":{"type":"drive","scope":"drive"}}""";
                    break;
                case "lsjson":
                    ListingRates.Add(TransferLimits.ApiRate);
                    if (MissingTargetRoot && args[1] == "google:target")
                        return Task.FromResult(new RcloneResponse(3, "", RcloneFailure.Missing));
                    output = JsonSerializer.Serialize(args[1].StartsWith("yandex:") ? Source : Destination);
                    break;
                case "about":
                    output = """{"free":100000}""";
                    break;
                case "mkdir":
                    if (args[1] == "google:target/empty" && !Destination.Any(entry => entry.Path == "empty"))
                        Destination.Add(new("empty", -1, true, null));
                    break;
                default: throw new InvalidOperationException("Unexpected synthetic Rclone command.");
            }
            return Task.FromResult(new RcloneResponse(0, output, RcloneFailure.None));
        }

        public Task ReadFileAsync(RemoteLocation source, Func<Stream, CancellationToken, Task> consume, CancellationToken token) =>
            throw new InvalidOperationException("The fake publisher owns synthetic payloads.");

        public IRcloneRunner WithSnapshot(RcloneReadSnapshot snapshot) => this;

        public Task<string> GetAccountBindingAsync(CloudConnection connection, CancellationToken token) =>
            Task.FromResult(connection.Name == "yandex" ? SourceBinding : AccountBinding);

        public async Task<BoundCloudRead> BindReadAsync(CloudConnection connection, string? expectedBinding, CancellationToken token)
        {
            var binding = await GetAccountBindingAsync(connection, token);
            if (expectedBinding is not null && expectedBinding != binding) throw new IOException("Cloud account or root changed.");
            return new(binding, new RcloneReadSnapshot(connection.Name, new Dictionary<string, string> { ["type"] = connection.Provider }));
        }

        public async Task EnsureDirectoryAsync(CloudConnection destination, RemoteLocation directory, string expectedBinding, CancellationToken token)
        {
            Assert.Equal(AccountBinding, expectedBinding);
            (await RunAsync(["mkdir", directory.Argument], token)).RequireSuccess();
        }

        public async Task PublishAsync(CloudConnection destination, PlannedFile file, int chunkMiB, Action<long> progress, Action retrying, CancellationToken token, string? expectedBinding = null, string? expectedSourceBinding = null, bool doubleBuffered = false)
        {
            Assert.Equal(AccountBinding, expectedBinding);
            Assert.Equal(SourceBinding, expectedSourceBinding);
            LastChunkMiB = chunkMiB;
            LastDoubleBuffered = doubleBuffered;
            token.ThrowIfCancellationRequested();
            PublicationStarted.TrySetResult();
            if (BlockPublication) await Task.Delay(Timeout.InfiniteTimeSpan, token);
            PublicationAttempts++;
            while (Failures.TryDequeue(out var failure))
            {
                if (failure != RcloneFailure.RateLimited) throw new RcloneException(failure);
                retrying();
                PublicationAttempts++;
            }
            Published.Add(file);
            var path = file.RelativePath;
            if (Destination.Any(entry => entry.Path == path)) throw new RcloneException(RcloneFailure.Conflict);
            Destination.Add(WrongCopiedHash ? File(path, "wrong") : Source.Single(entry => entry.Path == path));
            if (DuplicateAfterPublication) Destination.Add(File(path, "concurrent-hash"));
            progress(file.Length);
        }
    }
}
