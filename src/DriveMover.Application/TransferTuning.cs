using DriveMover.Domain;

namespace DriveMover.Application;

public sealed record TransferSettings(int Parallel, int ApiRate, bool Automatic);
public sealed record TransferStatus(TransferSettings Settings, int CurrentParallel, int MaximumParallel, int StreamLimit);

/// <summary>Shared only by tasks belonging to one worker attempt.</summary>
public sealed class TransferTuning
{
    private static readonly AsyncLocal<TransferTuning?> Ambient = new();
    public static TransferTuning? Current => Ambient.Value;
    public IDisposable Attach()
    {
        var previous = Current;
        Ambient.Value = this;
        return new Scope(previous);
    }

    private sealed class Scope(TransferTuning? previous) : IDisposable
    {
        public void Dispose() => Ambient.Value = previous;
    }

    private readonly SemaphoreSlim _admission = new(1);
    private readonly object _sync = new();
    private TaskCompletionSource _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _busy, _successes;
    private TransferStatus _status;
    public TransferStatus Status => Volatile.Read(ref _status);

    public TransferTuning(MigrationRequest request)
    {
        var initial = MigrationRouter.ValidateResources(request);
        var buffers = MigrationRouter.UsesDoubleBuffering(request) ? 2 : 1;
        var streams = Math.Min(16, request.MemoryBudgetMiB / (buffers * request.BufferMiB));
        // Four payloads per lane, each at most a quarter of a chunk or 1 MiB.
        var maximum = Math.Min(16, request.MemoryBudgetMiB / Math.Min(4, request.BufferMiB));
        _status = new(new(initial, request.ApiRequestsPerSecond, true), initial, maximum, streams);
    }

    public void Configure(TransferSettings settings)
    {
        if (settings.Parallel < 1 || settings.Parallel > Status.MaximumParallel || settings.ApiRate is < 0 or > 100)
            throw new IOException($"Choose 1–{Status.MaximumParallel} parallel operations and 0–100 API requests per second.");
        lock (_sync)
        {
            _successes = 0;
            Volatile.Write(ref _status, _status with { Settings = settings, CurrentParallel = settings.Parallel });
            Pulse();
        }
    }

    public void Feedback(bool throttled)
    {
        lock (_sync)
        {
            if (!_status.Settings.Automatic) return;
            var count = _status.CurrentParallel;
            if (!throttled && (count >= _status.Settings.Parallel || ++_successes < 8)) return;
            _successes = 0;
            Volatile.Write(ref _status, _status with { CurrentParallel = throttled ? Math.Max(1, count / 2) : count + 1 });
            Pulse();
        }
    }

    public async Task RunAsync(Func<Task> work, CancellationToken token)
    {
        // Give queued stages a turn before a fast producer reacquires a free slot.
        await _admission.WaitAsync(token);
        try
        {
            while (true)
            {
                Task changed;
                lock (_sync)
                {
                    token.ThrowIfCancellationRequested();
                    if (_busy < _status.CurrentParallel) { _busy++; break; }
                    changed = _changed.Task;
                }
                await changed.WaitAsync(token);
            }
        }
        finally { _admission.Release(); }
        try { await work(); }
        finally { lock (_sync) { _busy--; Pulse(); } }
    }

    private void Pulse()
    {
        _changed.TrySetResult();
        _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
