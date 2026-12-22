using System.Buffers;

namespace DriveMover.Engines.Cloud;

/// <summary>
/// Bounded ArrayPool wrapper that tracks active and peak payload buffer allocations
/// across concurrent transfer workers and guarantees zero buffer retention after disposal.
/// </summary>
public sealed class BoundedBufferPool
{
    private readonly ArrayPool<byte> _pool;
    private readonly long _hardLimitBytes;
    private long _currentBytes;
    private long _peakBytes;
    private int _currentBuffers;
    private int _peakBuffers;

    public BoundedBufferPool(long hardLimitBytes = long.MaxValue, ArrayPool<byte>? pool = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(hardLimitBytes);
        _hardLimitBytes = hardLimitBytes;
        _pool = pool ?? ArrayPool<byte>.Shared;
    }

    public long HardLimitBytes => _hardLimitBytes;
    public long CurrentRentedBytes => Interlocked.Read(ref _currentBytes);
    public long PeakRentedBytes => Interlocked.Read(ref _peakBytes);
    public int CurrentRentedBuffers => Volatile.Read(ref _currentBuffers);
    public int PeakRentedBuffers => Volatile.Read(ref _peakBuffers);

    public PooledPayload Rent(int exactLength)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(exactLength);
        if (exactLength == 0) return PooledPayload.Empty;

        while (true)
        {
            var observed = Interlocked.Read(ref _currentBytes);
            var updated = checked(observed + exactLength);
            if (updated > _hardLimitBytes)
                throw new InvalidOperationException($"Cloud payload buffer budget exceeded ({updated} > {_hardLimitBytes} bytes).");
            if (Interlocked.CompareExchange(ref _currentBytes, updated, observed) == observed)
            {
                UpdatePeak(ref _peakBytes, updated);
                break;
            }
        }

        var count = Interlocked.Increment(ref _currentBuffers);
        UpdatePeak(ref _peakBuffers, count);

        try
        {
            var array = _pool.Rent(exactLength);
            return new PooledPayload(this, array, exactLength);
        }
        catch
        {
            Interlocked.Add(ref _currentBytes, -exactLength);
            Interlocked.Decrement(ref _currentBuffers);
            throw;
        }
    }

    internal void Return(byte[] array, int exactLength)
    {
        try
        {
            _pool.Return(array, clearArray: false);
        }
        finally
        {
            Interlocked.Add(ref _currentBytes, -exactLength);
            Interlocked.Decrement(ref _currentBuffers);
        }
    }

    private static void UpdatePeak(ref long peakLocation, long candidate)
    {
        while (true)
        {
            var current = Interlocked.Read(ref peakLocation);
            if (candidate <= current || Interlocked.CompareExchange(ref peakLocation, candidate, current) == current)
                return;
        }
    }

    private static void UpdatePeak(ref int peakLocation, int candidate)
    {
        while (true)
        {
            var current = Volatile.Read(ref peakLocation);
            if (candidate <= current || Interlocked.CompareExchange(ref peakLocation, candidate, current) == current)
                return;
        }
    }
}

public sealed class PooledPayload : IDisposable
{
    public static readonly PooledPayload Empty = new(null, [], 0);

    private BoundedBufferPool? _owner;
    private byte[]? _array;
    private readonly int _length;

    internal PooledPayload(BoundedBufferPool? owner, byte[] array, int length)
    {
        _owner = owner;
        _array = array;
        _length = length;
    }

    public int Length => _length;

    public byte[] RawArray => _array ?? throw new ObjectDisposedException(nameof(PooledPayload));

    public Memory<byte> Memory
    {
        get
        {
            var array = _array ?? throw new ObjectDisposedException(nameof(PooledPayload));
            return array.AsMemory(0, _length);
        }
    }

    public ReadOnlyMemory<byte> ReadOnlyMemory => Memory;

    public Span<byte> Slice(int length)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan(length, _length);
        var array = _array ?? throw new ObjectDisposedException(nameof(PooledPayload));
        return array.AsSpan(0, length);
    }

    public Memory<byte> MemorySlice(int length)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan(length, _length);
        var array = _array ?? throw new ObjectDisposedException(nameof(PooledPayload));
        return array.AsMemory(0, length);
    }

    public void Dispose()
    {
        var array = Interlocked.Exchange(ref _array, null);
        var owner = Interlocked.Exchange(ref _owner, null);
        if (array is not null && owner is not null)
            owner.Return(array, _length);
    }
}
