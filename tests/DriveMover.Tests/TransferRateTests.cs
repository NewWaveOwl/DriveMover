using DriveMover.Application;
using DriveMover.Desktop;

namespace DriveMover.Tests;

public class TransferRateTests
{
    [Fact]
    public void BurstsUseOneMinuteForDisplayAndFiveMinutesForUsefulProgress()
    {
        var tracker = new TransferRateTracker();
        for (var second = 0; second < 300; second++)
        {
            var sample = tracker.Observe(TimeSpan.FromSeconds(second), second / 10 * 102400,
                second / 10 * 51200, second / 10, 3072000);
            if (second < 30) Assert.Null(sample.Eta);
        }
        var burst = tracker.Observe(TimeSpan.FromSeconds(300), 3072000, 1536000, 30, 3072000);
        Assert.Equal(10240, burst.Speed);
        Assert.Equal(0.1, burst.Files, 3);
        Assert.Equal(300d, burst.Eta);
        Assert.Contains("KiB/s", JobViewModel.FormatSpeed(burst.Speed));
        Assert.Contains(" B/s", JobViewModel.FormatSpeed(3));
        var stalled = tracker.Observe(TimeSpan.FromSeconds(361), 3072000, 1536000, 30, 3072000);
        Assert.Equal(0, stalled.Speed);
        Assert.Equal(0, stalled.Files);
        Assert.NotNull(stalled.Eta);
    }

    [Fact]
    public async Task SharedBackoffCancelsCleanlyAndDoesNotLeakToNextJob()
    {
        using (TransferLimits.Begin(new("a", "b")))
        {
            TransferLimits.RateLimited(TimeSpan.FromSeconds(20));
            using var cancel = new CancellationTokenSource();
            var waiting = TransferLimits.ApiAsync(cancel.Token);
            Assert.False(waiting.IsCompleted);
            await cancel.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
            Assert.True(TransferLimits.ApiWaitSeconds > 0);
        }
        using var next = TransferLimits.Begin(new("a", "b"));
        await TransferLimits.ApiAsync(default);
        Assert.Equal(0, TransferLimits.Waits);
    }
}
