using DriveMover.Domain;
using DriveMover.Infrastructure;

namespace DriveMover.Tests;

public sealed class WorkerTests : IDisposable
{
    private readonly string _root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "DriveMover.Tests", Guid.NewGuid().ToString("N"))).FullName;

    [Fact]
    public async Task WorkerPersistsAndSharesVerifiedJobsViaCurrentUserPipe()
    {
        var runtime = new AppRuntime(Path.Combine(_root, "state"));
        var source = Directory.CreateDirectory(Path.Combine(_root, "source")).FullName;
        var destination = Directory.CreateDirectory(Path.Combine(_root, "destination")).FullName;
        await File.WriteAllTextAsync(Path.Combine(source, "sample.txt"), "synthetic worker test");
        var plan = await runtime.Router.PlanAsync(new MigrationRequest(source, destination, 1));
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var host = new WorkerHost(runtime).RunAsync(cancellation.Token);
        try
        {
            var first = runtime.Worker;
            var id = await first.SubmitAsync(plan, cancellation.Token);
            StoredJob job;
            do
            {
                await Task.Delay(100, cancellation.Token);
                job = Assert.Single(await new WorkerClient(runtime.Root).ListAsync(cancellation.Token));
            } while (job.State is JobState.Queued or JobState.Running);
            Assert.Equal(id, job.Id);
            Assert.Equal(JobState.Verified, job.State);
            Assert.Equal(1, job.Result!.FilesVerified);
            Assert.Equal("synthetic worker test", await File.ReadAllTextAsync(Path.Combine(destination, "sample.txt")));
            Assert.True(File.Exists(Path.Combine(source, "sample.txt")));
            Assert.Equal(JobState.Verified, Assert.Single(new JobStore(runtime.Root).List()).State);
        }
        finally
        {
            await cancellation.CancelAsync();
            try { await host; } catch (OperationCanceledException) { }
        }
    }

    [Fact]
    public void InterruptedJobsAreRecoveredWithReviewedPlanAndAttempt()
    {
        var runtime = new AppRuntime(Path.Combine(_root, "state"));
        var store = new JobStore(runtime.Root);
        var request = new MigrationRequest("rclone://source/", "rclone://target/", 1, true);
        var plan = new MigrationPlan(request, [], [], [], 0, null, 1);
        var id = Guid.NewGuid();
        store.Save(new(id, plan, JobState.Running, new(MigrationPhase.Copying, 30, 10, 2, 1), Attempt: 2));
        store.RecoverInterrupted();
        var recovered = Assert.Single(new JobStore(runtime.Root).List());
        Assert.Equal(JobState.Paused, recovered.State);
        Assert.Equal(2, recovered.Attempt);
        Assert.Equal(10, recovered.Progress.TransferredBytes);
        Assert.Equal(request.SourcePath, recovered.Plan.Request.SourcePath);
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Directory.Delete(_root, true);
    }
}
