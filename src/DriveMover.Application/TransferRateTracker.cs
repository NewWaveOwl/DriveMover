namespace DriveMover.Application;

/// <summary>Attempt-local windows. Retries consume time but cannot inflate useful progress.</summary>
public sealed class TransferRateTracker
{
    private readonly record struct Point(double Time, long Sent, long Done, int Files);
    private readonly Queue<Point> _points = [];

    public (double Speed, double Files, double? Eta) Observe(TimeSpan elapsed, long sent, long done, int files, long total)
    {
        var now = elapsed.TotalSeconds;
        while (_points.TryPeek(out var oldest) && now - oldest.Time > 301) _points.Dequeue();
        var current = new Point(now, sent, done, files);
        if (_points.Count == 0 || now - _points.Last().Time >= 0.5) _points.Enqueue(current);
        var start = _points.Peek();
        var recent = _points.FirstOrDefault(point => now - point.Time <= 60, current);
        var seconds = now - recent.Time;
        var speed = seconds > 0 ? Math.Max(0, sent - recent.Sent) / seconds : 0;
        var rate = seconds > 0 ? Math.Max(0, files - recent.Files) / seconds : 0;
        double? eta = now - start.Time >= 30 && done > start.Done && total > done
            ? (total - done) * (now - start.Time) / (done - start.Done) : null;
        return (speed, rate, eta);
    }
}
