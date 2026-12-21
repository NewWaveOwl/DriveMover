using DriveMover.Domain;

namespace DriveMover.Application;

/// <summary>Recent entry throughput for one inspection stage and attempt.</summary>
public sealed class InspectionRateTracker
{
    private readonly Queue<(TimeSpan At, int Count)> _samples = new();
    private MigrationInspectionStage? _stage;
    private MigrationPhase? _phase;
    private int _attempt;
    private int _lastCount;
    private TimeSpan _lastAdvance;

    public double? Observe(MigrationPhase phase, MigrationInspectionProgress? inspection, int attempt, TimeSpan at)
    {
        if (inspection is null || phase is not (MigrationPhase.Scanning or MigrationPhase.Verifying))
        {
            _samples.Clear();
            _stage = null;
            return null;
        }
        if (_stage != inspection.Stage || _phase != phase || _attempt != attempt || inspection.Processed < _lastCount ||
            _samples.Count > 0 && at < _samples.Last().At)
        {
            _samples.Clear();
            _stage = inspection.Stage;
            _phase = phase;
            _attempt = attempt;
            _lastAdvance = at;
            _lastCount = inspection.Processed;
        }
        if (inspection.Processed > _lastCount) _lastAdvance = at;
        _lastCount = inspection.Processed;
        if (_samples.Count == 0 || at > _samples.Last().At) _samples.Enqueue((at, inspection.Processed));
        while (_samples.Count > 1 && (at - _samples.Peek().At > TimeSpan.FromSeconds(20) || _samples.Count > 64))
            _samples.Dequeue();
        var first = _samples.Peek();
        var elapsed = (at - first.At).TotalSeconds;
        var delta = inspection.Processed - first.Count;
        if (elapsed < 2 || delta <= 0 || at - _lastAdvance >= TimeSpan.FromSeconds(10)) return null;
        return delta / elapsed;
    }

    public static double? RemainingSeconds(MigrationInspectionProgress? inspection, double? entriesPerSecond) =>
        inspection?.DisplayTotal is int total && total > inspection.Processed && entriesPerSecond is > 0
            ? (total - inspection.Processed) / entriesPerSecond : null;
}
