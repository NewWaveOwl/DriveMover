using System.Diagnostics;
using System.Collections.Concurrent;
using DriveMover.Domain;

namespace DriveMover.Application;

// Shared by all transfer tasks in a job. A reservation is made against a monotonic clock.
public sealed class TransferLimits : IDisposable
{
    private static readonly AsyncLocal<TransferLimits?> Current = new();
    private static readonly AsyncLocal<DateTimeOffset?> RetryDeadline = new();
    private readonly TransferLimits? _previous;
    private readonly Pacer _bandwidth;
    private readonly SemaphoreSlim _apiGate = new(1);
    private readonly object _feedback = new();
    private double _nextRequest;
    private double _penalty = 1;
    private long _apiWaitTicks;
    private static double Now => Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;
    private readonly int _apiRate;
    private long _waits;
    private long _sent;
    private volatile bool _restricted;
    public static bool SourceStorageRestricted
    {
        get => Current.Value?._restricted ?? false;
        set { if (Current.Value is { } limits) limits._restricted = value; }
    }
    private readonly ConcurrentDictionary<string, byte> _recovery = new();

    private TransferLimits(MigrationRequest request)
    {
        _previous = Current.Value;
        _bandwidth = new(request.BandwidthLimitMiB * 1048576d);
        _apiRate = request.ApiRequestsPerSecond;
        Current.Value = this;
    }

    public static TransferLimits Begin(MigrationRequest request) => new(request);
    public static long Waits => Current.Value is { } limits ? Interlocked.Read(ref limits._waits) : 0;
    public static long Sent => Current.Value is { } limits ? Interlocked.Read(ref limits._sent) : 0;
    public static void RecordSent(int bytes)
    {
        if (Current.Value is { } limits) Interlocked.Add(ref limits._sent, bytes);
    }
    public static void RecordRecovery(string path) => Current.Value?._recovery.TryAdd(path, 0);
    public static void ClearRecovery(string path) => Current.Value?._recovery.TryRemove(path, out _);
    public static string[] PossibleRecoveryObjects => Current.Value?._recovery.Keys.ToArray() ?? [];
    public static int ApiRate => TransferTuning.Current?.Status.Settings.ApiRate ?? Current.Value?._apiRate ?? 0;
    public static DateTimeOffset? RetryAt { get => RetryDeadline.Value; set => RetryDeadline.Value = value; }
    public static Task BandwidthAsync(int bytes, CancellationToken token) =>
        Current.Value is { } limits ? limits.WaitAsync(limits._bandwidth, bytes, token) : Task.CompletedTask;
    public static double ApiWaitSeconds => Current.Value is { } limits
        ? Interlocked.Read(ref limits._apiWaitTicks) / (double)Stopwatch.Frequency : 0;
    public static Task ApiAsync(CancellationToken token) =>
        Current.Value is { } limits ? limits.WaitForApiAsync(token) : Task.CompletedTask;

    public static void RateLimited(TimeSpan? retryAfter)
    {
        if (Current.Value is not { } limits) return;
        lock (limits._feedback)
        {
            TransferTuning.Current?.Feedback(true);
            limits._penalty = Math.Min(16, limits._penalty * 2);
            limits._nextRequest = Math.Max(limits._nextRequest,
                Now + Math.Max(retryAfter?.TotalSeconds ?? 0, limits._penalty));
        }
    }

    public static void ApiSucceeded()
    {
        if (Current.Value is not { } limits) return;
        lock (limits._feedback) limits._penalty = Math.Max(1, limits._penalty * 0.95);
    }

    private async Task WaitForApiAsync(CancellationToken token)
    {
        var start = Stopwatch.GetTimestamp();
        var queued = _apiGate.WaitAsync(token);
        var waited = !queued.IsCompletedSuccessfully;
        await queued;
        try
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                double delay;
                lock (_feedback)
                {
                    var now = Now;
                    delay = _nextRequest - now;
                    if (delay <= 0)
                    {
                        var rate = ApiRate;
                        _nextRequest = now + (rate > 0 ? _penalty / rate : 0);
                        return;
                    }
                }
                // Recheck after waking in case another worker received Retry-After.
                waited = true;
                await Task.Delay(TimeSpan.FromMilliseconds(Math.Clamp(Math.Ceiling(delay * 1000), 1, 60000)), token);
            }
        }
        finally
        {
            if (waited)
            {
                Interlocked.Increment(ref _waits);
                Interlocked.Add(ref _apiWaitTicks, Stopwatch.GetTimestamp() - start);
            }
            _apiGate.Release();
        }
    }

    private Task WaitAsync(Pacer pacer, int units, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var delay = pacer.Reserve(units);
        if (delay <= TimeSpan.Zero) return Task.CompletedTask;
        Interlocked.Increment(ref _waits);
        return Task.Delay(delay, token);
    }

    public void Dispose() => Current.Value = _previous;

    private sealed class Pacer(double perSecond)
    {
        private readonly object _gate = new();
        private double _next;
        public TimeSpan Reserve(int units)
        {
            if (perSecond <= 0) return TimeSpan.Zero;
            lock (_gate)
            {
                var now = Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;
                var start = Math.Max(now, _next);
                _next = start + units / perSecond;
                return TimeSpan.FromSeconds(_next - now);
            }
        }
    }
}
