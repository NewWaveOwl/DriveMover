using System.Collections.Concurrent;
using System.Text;
using DriveMover.Application;
using DriveMover.Domain;
using DriveMover.Engines.Native;
using DriveMover.Infrastructure;
using Microsoft.Data.Sqlite;

namespace DriveMover.Tests;

public sealed class NotificationsStatsStagingTests : IDisposable
{
    private readonly string _root = Directory.CreateDirectory(
        Path.Combine(Path.GetTempPath(), "DriveMover.NotificationsStagingTests", Guid.NewGuid().ToString("N"))).FullName;

    [Fact]
    public async Task DiskStagingPolicy_ForbidsZeroLocalCopies_DirectCloud_AndOverlappingPaths()
    {
        var source = Directory.CreateDirectory(Path.Combine(_root, "src")).FullName;
        var destination = Directory.CreateDirectory(Path.Combine(_root, "dst")).FullName;
        var staging = Directory.CreateDirectory(Path.Combine(_root, "stage")).FullName;

        // ZeroLocalFileCopies + disk staging is strictly forbidden.
        Assert.Throws<NotSupportedException>(() =>
            MigrationRouter.ValidateResources(new MigrationRequest(source, destination,
                ZeroLocalFileCopies: true, StagingDirectory: staging, StagingBudgetMiB: 64)));

        // Budget without explicit directory (no silent staging) is rejected.
        Assert.Throws<ArgumentException>(() =>
            MigrationRouter.ValidateResources(new MigrationRequest(source, destination,
                StagingDirectory: null, StagingBudgetMiB: 64)));

        // Directory without positive budget is rejected.
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            MigrationRouter.ValidateResources(new MigrationRequest(source, destination,
                StagingDirectory: staging, StagingBudgetMiB: 0)));

        // Direct cloud engines reject local disk staging.
        var runtime = new AppRuntime(Path.Combine(_root, "state-validate"));
        Assert.Throws<NotSupportedException>(() =>
            runtime.Router.Select(new MigrationRequest("rclone://yd/a", "rclone://gd/b",
                Engine: EnginePreference.Rclone, StagingDirectory: staging, StagingBudgetMiB: 64)));

        // Overlapping staging directory with source or destination is rejected.
        var insideSource = Directory.CreateDirectory(Path.Combine(source, "nested-stage")).FullName;
        var insideDestination = Directory.CreateDirectory(Path.Combine(destination, "nested-stage")).FullName;
        var native = new NativeTransferEngine();
        await Assert.ThrowsAsync<IOException>(() =>
            native.PlanAsync(new MigrationRequest(source, destination, StagingDirectory: insideSource, StagingBudgetMiB: 64)));
        await Assert.ThrowsAsync<IOException>(() =>
            native.PlanAsync(new MigrationRequest(source, destination, StagingDirectory: insideDestination, StagingBudgetMiB: 64)));

        // AppSettings enforces identical mutual-exclusion rules.
        var settingsStore = new SettingsStore(Path.Combine(_root, "settings-state"));
        Assert.Throws<ArgumentException>(() =>
            settingsStore.Save(new AppSettings(ZeroLocalFileCopies: true, EnableDiskStaging: true, StagingDirectory: staging, StagingBudgetMiB: 128)));
        Assert.Throws<ArgumentException>(() =>
            settingsStore.Save(new AppSettings(Engine: EnginePreference.DirectCloud, EnableDiskStaging: true, StagingDirectory: staging, StagingBudgetMiB: 128)));
    }

    [Fact]
    public async Task ExplicitDiskStaging_EnforcesBudget_VerifiesCopies_AndAutoCleansWorkspaceAndCrashLeftovers()
    {
        var source = Directory.CreateDirectory(Path.Combine(_root, "copy-src")).FullName;
        var destination = Directory.CreateDirectory(Path.Combine(_root, "copy-dst")).FullName;
        var staging = Directory.CreateDirectory(Path.Combine(_root, "copy-stage")).FullName;
        var unrelatedUserFile = Path.Combine(staging, "keep-user-notes.txt");
        await File.WriteAllTextAsync(unrelatedUserFile, "user data outside owned workspace");

        // Oversized file (2 MiB > 1 MiB staging budget) blocks preflight safely.
        await File.WriteAllBytesAsync(Path.Combine(source, "too-big.bin"), new byte[2 * 1024 * 1024]);
        var native = new NativeTransferEngine();
        var blockedPlan = await native.PlanAsync(new MigrationRequest(
            source, destination, BufferMiB: 1, ParallelTransfers: 2, MemoryBudgetMiB: 16,
            StagingDirectory: staging, StagingBudgetMiB: 1));
        Assert.False(blockedPlan.CanStart);
        Assert.Contains(blockedPlan.Issues, issue => issue.IsBlocking && issue.Path == "too-big.bin");
        File.Delete(Path.Combine(source, "too-big.bin"));

        // Four 600 KiB files with ParallelTransfers = 3 and StagingBudgetMiB = 1 (1,048,576 bytes):
        // At most one 600 KiB file fits in the 1 MiB staging lease at a time, proving budget gating & auto-cleanup.
        for (var i = 0; i < 4; i++)
        {
            var bytes = new byte[600 * 1024];
            bytes.AsSpan().Fill((byte)(0x40 + i));
            await File.WriteAllBytesAsync(Path.Combine(source, $"part-{i:D2}.bin"), bytes);
        }

        var validPlan = await native.PlanAsync(new MigrationRequest(
            source, destination, BufferMiB: 1, ParallelTransfers: 3, MemoryBudgetMiB: 16,
            StagingDirectory: staging, StagingBudgetMiB: 1));
        Assert.True(validPlan.CanStart);

        var result = await native.ExecutePlanAsync(validPlan);
        Assert.Equal(4, result.FilesVerified);
        Assert.Equal(4 * 600 * 1024, result.BytesVerified);

        var postStatus = DiskStagingWorkspace.Inspect(staging);
        Assert.Equal(0, postStatus.ActiveStageFiles);
        Assert.Equal(0, postStatus.UsedBytes);
        Assert.True(File.Exists(unrelatedUserFile));

        // Simulate an abandoned crash artifact in .drivemover-staging and verify WorkerHost startup recovery purges it.
        var workspaceDir = Directory.CreateDirectory(Path.Combine(staging, DiskStagingWorkspace.WorkspaceFolderName)).FullName;
        var orphanStage = Path.Combine(workspaceDir, $"{DiskStagingWorkspace.StageFilePrefix}{Guid.NewGuid():N}{DiskStagingWorkspace.StageFileSuffix}");
        await File.WriteAllBytesAsync(orphanStage, new byte[4096]);
        Assert.Equal(1, DiskStagingWorkspace.Inspect(staging).ActiveStageFiles);

        var stateDir = Directory.CreateDirectory(Path.Combine(_root, "worker-recovery-state")).FullName;
        var runtime = new AppRuntime(stateDir);
        runtime.Settings.Save(new AppSettings(
            Engine: EnginePreference.Native, EnableDiskStaging: true, StagingDirectory: staging, StagingBudgetMiB: 128));

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var hostTask = new WorkerHost(runtime).RunAsync(cts.Token);
        try
        {
            _ = await runtime.Worker.ListPageAsync(token: cts.Token);
            Assert.Equal(0, DiskStagingWorkspace.Inspect(staging).ActiveStageFiles);
            Assert.False(File.Exists(orphanStage));
            Assert.True(File.Exists(unrelatedUserFile));
        }
        finally
        {
            await cts.CancelAsync();
            try { await hostTask; } catch (OperationCanceledException) { }
        }
    }

    [Fact]
    public async Task LocalNotifications_AndTransferStatistics_RedactSecrets_Deduplicate_AndAggregateSpeedHistory()
    {
        var stateDir = Directory.CreateDirectory(Path.Combine(_root, "notify-stats-state")).FullName;
        var source = Directory.CreateDirectory(Path.Combine(_root, "stats-src")).FullName;
        var destination = Directory.CreateDirectory(Path.Combine(_root, "stats-dst")).FullName;
        await File.WriteAllBytesAsync(Path.Combine(source, "alpha.bin"), Encoding.UTF8.GetBytes("verified-alpha-content"));
        await File.WriteAllBytesAsync(Path.Combine(source, "beta.bin"), new byte[512 * 1024]);

        var delivered = new ConcurrentQueue<LocalNotificationRecord>();
        var sink = new RecordingSink(delivered);
        var notificationService = new LocalNotificationService(stateDir, sink);
        var runtime = new AppRuntime(stateDir);
        runtime.Settings.Save(runtime.Settings.Load() with
        {
            NotifyOnCompletion = true,
            NotifyOnFailure = true
        });

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var hostTask = new WorkerHost(runtime, notifications: notificationService).RunAsync(cts.Token);
        try
        {
            var plan = await runtime.Router.PlanAsync(new MigrationRequest(source, destination, BufferMiB: 1, BandwidthLimitMiB: 2), cts.Token);
            var jobId = await runtime.Worker.SubmitAsync(plan, cts.Token);

            JobSummary completed;
            while (true)
            {
                completed = await runtime.Worker.GetSummaryAsync(jobId, cts.Token);
                if (completed.State is not (JobState.Queued or JobState.Running)) break;
                await Task.Delay(30, cts.Token);
            }
            Assert.Equal(JobState.Verified, completed.State);

            // Mutate destination and queue read-only verify -> triggers Unverified failure notification.
            await File.WriteAllTextAsync(Path.Combine(destination, "alpha.bin"), "tampered-after-copy", cts.Token);
            await runtime.Worker.VerifyAsync(jobId, cts.Token);

            JobSummary unverified;
            while (true)
            {
                unverified = await runtime.Worker.GetSummaryAsync(jobId, cts.Token);
                if (unverified.State is not (JobState.Queued or JobState.Running)) break;
                await Task.Delay(30, cts.Token);
            }
            Assert.Equal(JobState.Unverified, unverified.State);

            var storedNotifications = notificationService.List();
            Assert.Equal(2, storedNotifications.Count);
            Assert.Equal(2, delivered.Count);
            Assert.Contains(storedNotifications, n => n.Kind == NotificationKind.MigrationVerified && n.Attempt == 1);
            Assert.Contains(storedNotifications, n => n.Kind == NotificationKind.MigrationActionRequired && n.Attempt == 2);

            // Secret redaction & deduplication check on direct RecordJobOutcome calls.
            var failedJob = new StoredJob(Guid.NewGuid(), plan, JobState.Failed,
                new MigrationProgress(MigrationPhase.Failed, 100, 0, 1, 0),
                Error: "Provider failed access_token=super-secret-oauth-token", Attempt: 1);
            var redacted = notificationService.RecordJobOutcome(failedJob, runtime.Settings.Load());
            Assert.NotNull(redacted);
            Assert.DoesNotContain("super-secret-oauth-token", redacted!.Message, StringComparison.Ordinal);
            Assert.Null(notificationService.RecordJobOutcome(failedJob, runtime.Settings.Load()));

            // Aggregate transfer statistics & speed history verification.
            var store = new JobStore(stateDir);
            var sampleJobId = Guid.NewGuid();
            var t0 = DateTimeOffset.UtcNow.AddSeconds(-10);
            var s1 = new JobTelemetry(t0, 1, MigrationPhase.Copying, 2 * 1048576, 0, 4 * 1048576, 2 * 1048576, 1.0, 0, null, 2, 0, FilesPerSecond: 4.5, ApiWaitSeconds: 0.25);
            var s2 = new JobTelemetry(t0.AddSeconds(1), 1, MigrationPhase.Copying, 4 * 1048576, 4 * 1048576, 4 * 1048576, 4 * 1048576, 0, 1, null, 3, 0, FilesPerSecond: 8.0, ApiWaitSeconds: 0.5);
            store.Save(new StoredJob(sampleJobId, plan, JobState.Running, new MigrationProgress(MigrationPhase.Copying, 4 * 1048576, 2 * 1048576, 2, 0), Attempt: 1, Telemetry: s1));
            store.Save(new StoredJob(sampleJobId, plan, JobState.Verified, new MigrationProgress(MigrationPhase.Completed, 4 * 1048576, 4 * 1048576, 2, 2),
                Result: new MigrationResult(2, 4 * 1048576, plan.Request, BytesCopied: 4 * 1048576), Attempt: 1, Telemetry: s2, LastCopyBytes: 4 * 1048576), recordAttempt: false);

            var stats = await TransferStatisticsService.BuildAsync(runtime.Worker, historyLimit: 50, cancellationToken: cts.Token);
            Assert.Equal(2, stats.TotalJobs);
            Assert.Equal(1, stats.VerifiedJobs);
            Assert.Equal(1, stats.FailedOrBlockedJobs);
            Assert.True(stats.PeakBytesPerSecond >= 4 * 1048576);
            Assert.True(stats.AverageActiveBytesPerSecond >= 2 * 1048576);
            Assert.True(stats.PeakFilesPerSecond >= 8.0);
            Assert.Contains(stats.ByEngine, e => e.Engine == "Native" && e.Jobs == 2);
            Assert.True(stats.SpeedHistory.Count >= 2);

            notificationService.Clear();
            Assert.Empty(notificationService.List());
        }
        finally
        {
            await cts.CancelAsync();
            try { await hostTask; } catch (OperationCanceledException) { }
            SqliteConnection.ClearAllPools();
        }
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        for (var attempt = 0; attempt < 10; attempt++)
        {
            if (!Directory.Exists(_root)) return;
            try { Directory.Delete(_root, recursive: true); return; }
            catch (IOException) { Thread.Sleep(100); }
        }
    }

    private sealed class RecordingSink(ConcurrentQueue<LocalNotificationRecord> records) : ILocalNotificationSink
    {
        public void Notify(LocalNotificationRecord record) => records.Enqueue(record);
    }
}
