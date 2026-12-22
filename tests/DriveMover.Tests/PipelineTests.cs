using DriveMover.Application;
using DriveMover.Domain;
using DriveMover.Engines.Rclone;
using DriveMover.Infrastructure;
using Microsoft.Data.Sqlite;

namespace DriveMover.Tests;

public class PipelineTests
{
    private static MigrationRequest Request => new("rclone://source/test", "rclone://target/test", 1, true,
        EnginePreference.Rclone, ParallelTransfers: 2, MemoryBudgetMiB: 8, ApiRequestsPerSecond: 4);
    private static PlannedFile[] Files => Enumerable.Range(0, 50).Select(n =>
        new PlannedFile(n.ToString(), "a", "b", 1, DateTime.UtcNow, FileDisposition.Copy)).ToArray();

    [Fact]
    public async Task StagesOverlapAndKeepFileBytesPaired()
    {
        var firstUpload = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var downloads = 0;
        var uploads = 0;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await SmallFilePipeline.RunAsync(Files, 1, new(Request), async (file, ct) =>
        {
            if (Interlocked.Increment(ref downloads) == 2) await firstUpload.Task.WaitAsync(ct);
            return [byte.Parse(file.RelativePath)];
        }, (file, bytes, ct) =>
        {
            firstUpload.TrySetResult();
            Assert.Equal(byte.Parse(file.RelativePath), Assert.Single(bytes!));
            Interlocked.Increment(ref uploads);
            return Task.CompletedTask;
        }, timeout.Token);
        Assert.Equal(50, downloads);
        Assert.Equal(downloads, uploads);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FailureStopsBothStagesWithoutHanging(bool read)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await Assert.ThrowsAsync<IOException>(() => SmallFilePipeline.RunAsync(Files, 1, new(Request),
            (_, _) => read ? throw new IOException("source") : Task.FromResult<byte[]?>([1]),
            (_, _, _) => throw new IOException("destination"), timeout.Token));
    }

    [Fact]
    public void CongestionBacksOffThenRecoversOnlyToConfiguredCap()
    {
        var tuning = new TransferTuning(Request);
        Assert.Equal(8, tuning.Status.MaximumParallel);
        Assert.Equal(4, tuning.Status.StreamLimit);
        Assert.Throws<IOException>(() => tuning.Configure(new(9, 10, true)));
        Assert.Throws<IOException>(() => tuning.Configure(new(1, 101, true)));
        tuning.Configure(new(4, 8, true));
        tuning.Feedback(true);
        Assert.Equal(2, tuning.Status.CurrentParallel);
        for (var i = 0; i < 8; i++) tuning.Feedback(false);
        Assert.Equal(3, tuning.Status.CurrentParallel);
        for (var i = 0; i < 20; i++) tuning.Feedback(false);
        Assert.Equal(4, tuning.Status.CurrentParallel);
        tuning.Configure(new(3, 4, false));
        tuning.Feedback(true);
        Assert.Equal(3, tuning.Status.CurrentParallel);
    }

    [Fact]
    public async Task LiveChangeReachesRunningEngineWithoutRestartingOrChangingPlan()
    {
        var root = Directory.CreateTempSubdirectory("DriveMoverTuning").FullName;
        var runtime = new AppRuntime(root);
        var engine = new HeldEngine();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var host = new WorkerHost(runtime, new MigrationRouter([engine])).RunAsync(timeout.Token);
        try
        {
            var client = runtime.Worker;
            var id = await client.SubmitAsync(new(Request, Files, [], [], 0, null, 2), timeout.Token);
            await engine.Started.Task.WaitAsync(timeout.Token);
            Assert.Equal(2, (await client.TuneAsync(id)).CurrentParallel);
            await Assert.ThrowsAsync<IOException>(() => client.TuneAsync(id, new(9, 4, false)));
            var settings = new TransferSettings(4, 12, true);
            Assert.Equal(settings, (await client.TuneAsync(id, settings)).Settings);
            engine.Read.TrySetResult();
            Assert.Equal(12, await engine.Rate.Task.WaitAsync(timeout.Token));
            Assert.Equal(1, engine.Attempts);
            Assert.Equal(4, (await client.GetPlanAsync(id)).Request.ApiRequestsPerSecond);
        }
        finally
        {
            engine.Read.TrySetResult();
            await timeout.CancelAsync();
            try { await host; } catch (OperationCanceledException) { }
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task LargeStreamsStayWithinBudgetWhenSmallFileConcurrencyIsRaised()
    {
        var tuning = new TransferTuning(Request with { BufferMiB = 64, MemoryBudgetMiB = 512, ParallelTransfers = 4 });
        Assert.Equal(4, tuning.Status.StreamLimit);
        Assert.Equal(16, tuning.Status.MaximumParallel);
        tuning.Configure(new(12, 8, true));
        var files = Files.Select((f, n) => n % 2 == 0 ? f with { Length = 100000000 } : f).ToArray();
        var streams = 0;
        var reads = 0;
        await SmallFilePipeline.RunAsync(files, 64, tuning, (file, ct) =>
        {
            Assert.Equal(1, file.Length);
            Interlocked.Increment(ref reads);
            return Task.FromResult<byte[]?>([1]);
        }, async (file, payload, ct) =>
        {
            if (file.Length == 1) { Assert.NotNull(payload); return; }
            Assert.Null(payload);
            Assert.InRange(Interlocked.Increment(ref streams), 1, 4);
            await Task.Delay(5, ct);
            Interlocked.Decrement(ref streams);
        }, default);
        Assert.Equal(25, reads);
    }

    [Fact]
    public async Task CancellationUnblocksQueuedDownloadsAndUploads()
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var work = SmallFilePipeline.RunAsync(Files, 1, new TransferTuning(Request), (_, _) => Task.FromResult<byte[]?>([1]),
            (_, _, ct) => { ready.TrySetResult(); return Task.Delay(Timeout.Infinite, ct); }, stop.Token);
        await ready.Task.WaitAsync(stop.Token);
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => work.WaitAsync(TimeSpan.FromSeconds(2)));
    }

    [Fact]
    public async Task RaisingLimitAdmitsWaitingWorkAndProviderBackoffReducesParallelism()
    {
        var tuning = new TransferTuning(Request);
        tuning.Configure(new(1, 4, true));
        using var scope = tuning.Attach();
        using var limits = TransferLimits.Begin(Request);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = tuning.RunAsync(() => release.Task.WaitAsync(stop.Token), stop.Token);
        var second = tuning.RunAsync(() => Task.CompletedTask, stop.Token);
        Assert.False(second.IsCompleted);
        tuning.Configure(new(4, 8, true));
        await second;
        TransferLimits.RateLimited(TimeSpan.FromSeconds(3));
        Assert.Equal(2, tuning.Status.CurrentParallel);
        Assert.Equal(8, TransferLimits.ApiRate);
        release.SetResult();
        await first;
    }

    private sealed class HeldEngine : ITransferEngine
    {
        public EnginePreference Kind => EnginePreference.Rclone;
        public bool SupportsZeroLocalFileCopies => true;
        public int Attempts;
        public readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Read = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource<int> Rate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task<MigrationResult> ExecutePlanAsync(MigrationPlan plan, IProgress<MigrationProgress>? progress, CancellationToken token)
        {
            Interlocked.Increment(ref Attempts);
            using var limits = TransferLimits.Begin(plan.Request);
            Started.TrySetResult();
            await Read.Task.WaitAsync(token);
            Rate.TrySetResult(TransferLimits.ApiRate);
            return new(0, 0);
        }
        public Task<MigrationPlan> PlanAsync(MigrationRequest request, CancellationToken token) => throw new NotSupportedException();
        public Task<MigrationResult> CopyAsync(MigrationRequest request, IProgress<MigrationProgress>? progress, CancellationToken token) => throw new NotSupportedException();
        public Task<MigrationResult> VerifyPlanAsync(MigrationPlan plan, IProgress<MigrationProgress>? progress, CancellationToken token) => throw new NotSupportedException();
    }
}
