using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using static Helm.Platform.Windows.Interop.NativeMethods;

namespace Helm.Platform.Windows.Pdh;

/// <summary>
/// A PDH query holding a fixed set of counters. Collect once per tick, then read each counter.
/// Rate counters ("/sec", "% … Time") need two collections before their first valid value.
/// Use from the sampling thread only.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class PdhQuery : IDisposable
{
    private readonly List<PdhCounter> _counters = [];
    private nint _handle;

    private PdhQuery(nint handle) => _handle = handle;

    /// <summary>Opens a query on the local machine, or returns null when PDH is unavailable.</summary>
    public static PdhQuery? TryOpen() =>
        PdhOpenQuery(null, 0, out var handle) == PdhStatusSuccess ? new PdhQuery(handle) : null;

    /// <summary>
    /// Adds a counter by its English path (independent of the UI language), for example
    /// <c>\Processor Information(*)\% Processor Performance</c>. Returns null when the counter does not exist here.
    /// </summary>
    public PdhCounter? TryAddCounter(string englishPath)
    {
        ObjectDisposedException.ThrowIf(_handle == 0, this);
        if (PdhAddEnglishCounter(_handle, englishPath, 0, out var counter) != PdhStatusSuccess)
        {
            return null;
        }

        var result = new PdhCounter(counter, englishPath);
        _counters.Add(result);
        return result;
    }

    /// <summary>Samples all counters of this query.</summary>
    public bool Collect() => Collect(out _);

    /// <summary>Samples all counters of this query; <paramref name="status"/> is the PDH status code.</summary>
    /// <remarks><c>PDH_NO_DATA</c> means the queried objects have no instances right now.</remarks>
    public bool Collect(out uint status)
    {
        status = _handle == 0 ? PdhInvalidHandle : PdhCollectQueryData(_handle);
        return status == PdhStatusSuccess;
    }

    public void Dispose()
    {
        if (_handle == 0)
        {
            return;
        }

        // Closing the query also removes its counters.
        _ = PdhCloseQuery(_handle);
        _handle = 0;
        foreach (var counter in _counters)
        {
            counter.Release();
        }
    }
}

/// <summary>One counter of a <see cref="PdhQuery"/>; wildcard counters are read as arrays.</summary>
[SupportedOSPlatform("windows")]
internal sealed unsafe class PdhCounter
{
    private nint _handle;
    private byte* _buffer;
    private uint _bufferSize;

    internal PdhCounter(nint handle, string path)
    {
        _handle = handle;
        Path = path;
    }

    public string Path { get; }

    /// <summary>Reads a single-instance counter as a double (not capped at 100).</summary>
    public bool TryGetValue(out double value)
    {
        value = double.NaN;
        if (_handle == 0 ||
            PdhGetFormattedCounterValue(_handle, PdhFmtDouble | PdhFmtNoCap100, out _, out var raw) != PdhStatusSuccess ||
            !IsValid(raw.CStatus))
        {
            return false;
        }

        value = raw.DoubleValue;
        return true;
    }

    /// <summary>
    /// Reads all instances of a wildcard counter. The returned view points into a buffer that this counter
    /// reuses, so it is valid until the next call. The buffer only grows; steady-state reads allocate nothing.
    /// </summary>
    public bool TryGetArray(out PdhArray items)
    {
        items = default;
        if (_handle == 0)
        {
            return false;
        }

        for (var attempt = 0; attempt < 4; attempt++)
        {
            var size = _bufferSize;
            var status = PdhGetFormattedCounterArray(_handle, PdhFmtDouble | PdhFmtNoCap100, ref size, out var count,
                _buffer);
            if (status == PdhStatusSuccess)
            {
                items = new PdhArray((PdhFmtCounterValueItem*)_buffer, (int)count);
                return true;
            }

            if (status != PdhMoreData)
            {
                return false;
            }

            // Instances can appear between the size query and the read; leave headroom.
            Grow(size + (size / 4) + 256);
        }

        return false;
    }

    internal void Release()
    {
        _handle = 0;
        if (_buffer is not null)
        {
            NativeMemory.Free(_buffer);
            _buffer = null;
            _bufferSize = 0;
        }
    }

    private void Grow(uint size)
    {
        if (_buffer is not null)
        {
            NativeMemory.Free(_buffer);
        }

        _buffer = (byte*)NativeMemory.Alloc(size);
        _bufferSize = size;
    }

    internal static bool IsValid(uint cstatus) => cstatus is PdhCStatusValidData or PdhCStatusNewData;
}

/// <summary>View over the instances returned by <see cref="PdhCounter.TryGetArray"/>.</summary>
[SupportedOSPlatform("windows")]
internal readonly unsafe ref struct PdhArray
{
    private readonly PdhFmtCounterValueItem* _items;

    internal PdhArray(PdhFmtCounterValueItem* items, int count)
    {
        _items = items;
        Count = count;
    }

    public int Count { get; }

    /// <summary>Instance name, for example <c>pid_1234_luid_0x00000000_0x0000D1F2_phys_0_eng_0_engtype_3D</c>.</summary>
    public ReadOnlySpan<char> GetName(int index)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual((uint)index, (uint)Count, nameof(index));
        return MemoryMarshal.CreateReadOnlySpanFromNullTerminated(_items[index].Name);
    }

    /// <summary>Value of one instance; false when PDH marked it invalid (for example the first sample of a rate).</summary>
    public bool TryGetValue(int index, out double value)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual((uint)index, (uint)Count, nameof(index));
        var item = _items[index].Value;
        value = item.DoubleValue;
        return PdhCounter.IsValid(item.CStatus);
    }
}
