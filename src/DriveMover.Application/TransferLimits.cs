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
    private readonly Pacer _api;
    private readonly int _apiRate;
    private long _waits;
    private long _sent;
    private readonly ConcurrentDictionary<string, byte> _recovery = new();

    private TransferLimits(MigrationRequest request)
    {
        _previous = Current.Value;
        _bandwidth = new(request.BandwidthLimitMiB * 1048576d);
        _api = new(request.ApiRequestsPerSecond);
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
    public static int ApiRate => Current.Value?._apiRate ?? 0;
    public static DateTimeOffset? RetryAt { get => RetryDeadline.Value; set => RetryDeadline.Value = value; }
    public static Task BandwidthAsync(int bytes, CancellationToken token) =>
        Current.Value is { } limits ? limits.WaitAsync(limits._bandwidth, bytes, token) : Task.CompletedTask;
    public static Task ApiAsync(CancellationToken token) =>
        Current.Value is { } limits ? limits.WaitAsync(limits._api, 1, token) : Task.CompletedTask;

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
