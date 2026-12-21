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
        var settings = new AppSettings(EnginePreference.Rclone, 8, 2, 64, true, 10, 5, true);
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

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Directory.Delete(_root, true);
    }
}
