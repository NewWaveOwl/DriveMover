using DriveMover.Domain;
using DriveMover.Engines.Rclone;
using DriveMover.Infrastructure;
using DriveMover.Application;

namespace DriveMover.Tests;

public sealed class QueueAndSettingsTests : IDisposable
{
    private readonly string _root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "DriveMover.Tests", Guid.NewGuid().ToString("N"))).FullName;

    [Fact]
    public async Task QueuePauseStopRetryAndReadOnlyVerificationPersistAcrossHosts()
    {
        var runtime = new AppRuntime(Path.Combine(_root, "state"));
        var source = Directory.CreateDirectory(Path.Combine(_root, "source")).FullName;
        var destination = Directory.CreateDirectory(Path.Combine(_root, "destination")).FullName;
        var other = Directory.CreateDirectory(Path.Combine(_root, "other")).FullName;
        await File.WriteAllBytesAsync(Path.Combine(source, "file.bin"), new byte[4 * 1024 * 1024]);
        var plan = await runtime.Router.PlanAsync(new(source, destination, 1, BandwidthLimitMiB: 1));
        var second = await runtime.Router.PlanAsync(new(source, other, 1));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var host = new WorkerHost(runtime).RunAsync(timeout.Token);
        var worker = runtime.Worker;
        async Task<JobSummary> Wait(Guid id, Func<JobState,bool> done)
        {
            while (true)
            {
                var job = await worker.GetSummaryAsync(id, timeout.Token);
                if (done(job.State)) return job;
                await Task.Delay(30, timeout.Token);
            }
        }
        try
        {
            var firstId = await worker.SubmitAsync(plan, timeout.Token);
            await Wait(firstId, state => state == JobState.Running);
            var secondId = await worker.SubmitAsync(second, timeout.Token);
            Assert.Equal(JobState.Queued, (await worker.GetSummaryAsync(secondId, timeout.Token)).State);
            await Assert.ThrowsAsync<IOException>(() => worker.CancelAsync(secondId, false, timeout.Token));
            await worker.PauseAsync(secondId, timeout.Token);
            Assert.Equal(JobState.Paused, (await worker.GetSummaryAsync(secondId, timeout.Token)).State);
            await worker.CancelAsync(firstId, true, timeout.Token);
            await Wait(firstId, state => state == JobState.Stopped);
            Assert.True(File.Exists(Path.Combine(source, "file.bin")));
            await worker.StopAsync(timeout.Token);
            await host;
            host = new WorkerHost(runtime).RunAsync(timeout.Token);
            Assert.Equal(JobState.Stopped, (await worker.GetSummaryAsync(firstId, timeout.Token)).State);
            Assert.Equal(JobState.Paused, (await worker.GetSummaryAsync(secondId, timeout.Token)).State);
            await worker.ResumeAsync(secondId, timeout.Token);
            var verified = await Wait(secondId, state => state == JobState.Verified || state == JobState.Failed);
            Assert.Equal(JobState.Verified, verified.State);
            Assert.Equal(4 * 1024 * 1024, verified.Telemetry!.VerifiedBytes);
            Assert.NotEmpty(await worker.GetTelemetryAsync(secondId, timeout.Token));
            await File.WriteAllTextAsync(Path.Combine(other, "file.bin"), "changed");
            await worker.VerifyAsync(secondId, timeout.Token);
            var checkedJob = await Wait(secondId, state => state is JobState.Unverified or JobState.Failed);
            Assert.Equal(JobState.Unverified, checkedJob.State);
            Assert.Equal("changed", await File.ReadAllTextAsync(Path.Combine(other, "file.bin")));
            Assert.True(File.Exists(Path.Combine(source, "file.bin")));
            var report = Path.Combine(_root, "report.json");
            await MigrationReports.ExportAsync(worker, secondId, report, false, timeout.Token);
            Assert.Contains("Unverified", await File.ReadAllTextAsync(report));
            await Assert.ThrowsAsync<IOException>(() => MigrationReports.ExportAsync(worker, secondId, report, false, timeout.Token));
        }
        finally
        {
            await timeout.CancelAsync();
            try { await host; } catch (OperationCanceledException) { }
        }
    }

    [Fact]
    public void SettingsAreValidatedAndPersisted()
    {
        var store = new SettingsStore(_root);
        var settings = new AppSettings(EnginePreference.Rclone, 8, 2, 64, true, 10, 5, true, PersistFolderMetadata: true);
        store.Save(settings);
        Assert.Equal(settings, new SettingsStore(_root).Load());
        Assert.Throws<ArgumentOutOfRangeException>(() => store.Save(settings with { MemoryBudgetMiB = 1 }));
        Assert.Equal(settings, store.Load());
        Assert.DoesNotContain("synthetic-token", DiagnosticRedactor.Redact("access_token=synthetic-token"));
    }

    [Fact]
    public async Task WindowsCredentialStoreEncryptsDedicatedConfigUsingPinnedExecutable()
    {
        if (!OperatingSystem.IsWindows()) return;
        var runtime = new AppRuntime(Path.Combine(_root, "state"));
        await runtime.Provisioner.InstallAsync();
        var fixture = Path.Combine(_root, "synthetic.conf");
        await File.WriteAllTextAsync(fixture, "[test-google]\ntype = drive\nscope = drive.readonly\n");
        await runtime.Connections.ImportAsync(fixture);
        var stored = await File.ReadAllTextAsync(Path.Combine(runtime.Root, "rclone.conf"));
        Assert.Contains("RCLONE_ENCRYPT_V0:", stored);
        Assert.DoesNotContain("test-google", stored);
        Assert.True(File.Exists(Path.Combine(runtime.Root, "rclone-password.dpapi")));
        var reopened = new AppRuntime(runtime.Root);
        Assert.Equal("test-google", Assert.Single(await reopened.Connections.ListAsync()).Name);
        await reopened.Connections.DisconnectAsync("test-google");
        Assert.Empty(await reopened.Connections.ListAsync());
        Assert.Contains("RCLONE_ENCRYPT_V0:", await File.ReadAllTextAsync(Path.Combine(runtime.Root, "rclone.conf")));
    }

    [Fact]
    public async Task ReviewRetryAfterReadOnlyCheckCanFinishStoppedCopy()
    {
        var runtime = new AppRuntime(Path.Combine(_root, "state"));
        var source = Directory.CreateDirectory(Path.Combine(_root, "source")).FullName;
        var target = Directory.CreateDirectory(Path.Combine(_root, "target")).FullName;
        await File.WriteAllTextAsync(Path.Combine(source, "file.txt"), "test");
        var plan = await runtime.Router.PlanAsync(new(source, target, 1));
        var id = Guid.NewGuid();
        new JobStore(runtime.Root).Save(new(id, plan, JobState.Stopped,
            new(MigrationPhase.Stopped, plan.TotalBytes, 0, 1, 0), Attempt: 1));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var host = new WorkerHost(runtime).RunAsync(timeout.Token);
        var worker = runtime.Worker;
        async Task<JobSummary> WaitForCompletion()
        {
            while (true)
            {
                var job = await worker.GetSummaryAsync(id, timeout.Token);
                if (job.State is not (JobState.Running or JobState.Queued)) return job;
                await Task.Delay(30, timeout.Token);
            }
        }
        try
        {
            await worker.VerifyAsync(id, timeout.Token);
            var unverified = await WaitForCompletion();
            Assert.Equal(JobState.Unverified, unverified.State);
            Assert.True(unverified.VerifyOnly);
            Assert.False(File.Exists(Path.Combine(target, "file.txt")));
            await worker.ResumeAsync(id, timeout.Token);
            var completed = await WaitForCompletion();
            Assert.Equal(JobState.Verified, completed.State);
            Assert.False(completed.VerifyOnly);
            Assert.Equal("test", await File.ReadAllTextAsync(Path.Combine(target, "file.txt")));
            await Assert.ThrowsAsync<IOException>(() => worker.ResumeAsync(id, timeout.Token));
        }
        finally
        {
            await timeout.CancelAsync();
            try { await host; } catch (OperationCanceledException) { }
        }
    }

    [Fact]
    public async Task ReviewFailedPreflightReportRetainsReviewedTotals()
    {
        var runtime = new AppRuntime(Path.Combine(_root, "state"));
        var source = Directory.CreateDirectory(Path.Combine(_root, "source")).FullName;
        var target = Directory.CreateDirectory(Path.Combine(_root, "target")).FullName;
        var path = Path.Combine(source, "file.txt");
        await File.WriteAllTextAsync(path, "reviewed");
        var plan = await runtime.Router.PlanAsync(new(source, target, 1));
        await File.AppendAllTextAsync(path, " changed");
        // A previously persisted failed job can still contain the old scanning counters.
        var previousId = Guid.NewGuid();
        new JobStore(runtime.Root).Save(new(previousId, plan, JobState.Failed,
            new(MigrationPhase.Failed, 0, 0, 0, 0), Attempt: 1));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var host = new WorkerHost(runtime).RunAsync(timeout.Token);
        var worker = runtime.Worker;
        try
        {
            var id = await worker.SubmitAsync(plan, timeout.Token);
            JobSummary job;
            do
            {
                await Task.Delay(30, timeout.Token);
                job = await worker.GetSummaryAsync(id, timeout.Token);
            } while (job.State is JobState.Queued or JobState.Running);
            Assert.Equal(JobState.Failed, job.State);
            Assert.Equal(plan.Files.Count, job.Progress.TotalFiles);
            Assert.Equal(plan.TotalBytes, job.Progress.TotalBytes);
            foreach (var reportId in new[] { id, previousId })
            {
                var report = Path.Combine(_root, $"{reportId}.json");
                await MigrationReports.ExportAsync(worker, reportId, report, false, timeout.Token);
                using var data = System.Text.Json.JsonDocument.Parse(await File.ReadAllTextAsync(report));
                Assert.Equal(plan.Files.Count, data.RootElement.GetProperty("ReviewedFiles").GetInt32());
                Assert.Equal(plan.TotalBytes, data.RootElement.GetProperty("ReviewedBytes").GetInt64());
                var csv = Path.Combine(_root, $"{reportId}.csv");
                await MigrationReports.ExportAsync(worker, reportId, csv, true, timeout.Token);
                var fields = (await File.ReadAllLinesAsync(csv, timeout.Token))[1].Split(',');
                Assert.Equal($"\"{plan.Files.Count}\"", fields[3]);
                Assert.Equal($"\"{plan.TotalBytes}\"", fields[4]);
            }
        }
        finally
        {
            await timeout.CancelAsync();
            try { await host; } catch (OperationCanceledException) { }
        }
    }

    [Fact]
    public async Task EmptyNativePlanCannotVerifyMissingDestinationRoot()
    {
        var runtime = new AppRuntime(Path.Combine(_root, "state"));
        var source = Directory.CreateDirectory(Path.Combine(_root, "empty-source")).FullName;
        var destination = Directory.CreateDirectory(Path.Combine(_root, "empty-destination")).FullName;
        var plan = await runtime.Router.PlanAsync(new(source, destination, 1));
        Assert.True(plan.CanStart);
        var copied = await runtime.Router.ExecutePlanAsync(plan);
        Assert.Equal(0, copied.FilesVerified);
        var before = await runtime.Router.VerifyPlanAsync(plan);
        Assert.Empty(before.VerificationIssues!);
        var moved = Path.Combine(_root, "moved-destination");
        Directory.Move(destination, moved);
        var after = await runtime.Router.VerifyPlanAsync(plan);
        Assert.Contains(after.VerificationIssues!, issue => issue.IsBlocking);
        Assert.False(Directory.Exists(destination));
        await File.WriteAllTextAsync(destination, "synthetic file in place of folder");
        var wrongType = await runtime.Router.VerifyPlanAsync(plan);
        Assert.Contains(wrongType.VerificationIssues!, issue => issue.IsBlocking);
        File.Delete(destination);
        try { Directory.CreateSymbolicLink(destination, moved); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException) { return; }
        var linked = await runtime.Router.VerifyPlanAsync(plan);
        Assert.Contains(linked.VerificationIssues!, issue => issue.IsBlocking);
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Directory.Delete(_root, true);
    }
}
