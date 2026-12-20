using System.Diagnostics;
using Helm.Platform;

namespace Helm.Runtime;

/// <summary>
/// Measures what HELM itself costs (spec section 10, self-accounting): average CPU over the last minute from the
/// process's own CPU time, and memory from the OS. Cheap enough to call from a status bar every second: CPU time is
/// recorded at most every <see cref="CpuSampleSpacing"/>, memory is read at most every <see cref="MemoryCacheTime"/>.
/// </summary>
/// <remarks>Thread-safe. In a <see cref="LocalSession"/> the numbers cover the whole process, UI included.</remarks>
public sealed class SelfAccounting : IDisposable
{
    /// <summary>The CPU average covers this much time (or the process lifetime, when shorter).</summary>
    public static TimeSpan CpuWindow { get; } = TimeSpan.FromMinutes(1);

    /// <summary>Minimum spacing of the CPU time points in the ring.</summary>
    public static TimeSpan CpuSampleSpacing { get; } = TimeSpan.FromSeconds(5);

    /// <summary>Memory is read from the OS at most this often.</summary>
    public static TimeSpan MemoryCacheTime { get; } = TimeSpan.FromSeconds(10);

    // One point per spacing over the window, plus the one just outside it that anchors the oldest delta.
    private const int RingSize = 14;

    private readonly Lock _lock = new();
    private readonly TimeProvider _time;
    private readonly Func<TimeSpan> _cpuTime;
    private readonly Func<(ulong PrivateBytes, ulong WorkingSetBytes)> _memory;
    private readonly (long Timestamp, TimeSpan Cpu)[] _ring = new (long, TimeSpan)[RingSize];
    private readonly Process? _process;
    private int _count;
    private int _next;
    private long _memoryReadAt;
    private bool _hasMemory;
    private (ulong PrivateBytes, ulong WorkingSetBytes) _cachedMemory;

    /// <summary>Measures the current process.</summary>
    public SelfAccounting(TimeProvider? timeProvider = null)
    {
        _time = timeProvider ?? TimeProvider.System;
        _process = Process.GetCurrentProcess();
        _cpuTime = static () => Environment.CpuUsage.TotalTime;
        _memory = ReadOwnMemory;
        Record();
    }

    /// <summary>For tests: measures through the given functions.</summary>
    internal SelfAccounting(TimeProvider timeProvider, Func<TimeSpan> cpuTime,
        Func<(ulong PrivateBytes, ulong WorkingSetBytes)> memory)
    {
        _time = timeProvider;
        _cpuTime = cpuTime;
        _memory = memory;
        Record();
    }

    /// <summary>
    /// Adds a CPU time point if the last one is older than <see cref="CpuSampleSpacing"/>. Called by the session on
    /// the sampling thread every tick and by every query, so the window stays filled while nobody looks.
    /// </summary>
    public void Record()
    {
        var now = _time.GetTimestamp();
        lock (_lock)
        {
            if (_count > 0 && _time.GetElapsedTime(Newest().Timestamp, now) < CpuSampleSpacing)
            {
                return;
            }

            _ring[_next] = (now, _cpuTime());
            _next = (_next + 1) % RingSize;
            _count = Math.Min(_count + 1, RingSize);
        }
    }

    /// <summary>Average CPU of the process over about the last minute, in percent of one core; NaN until measurable.</summary>
    public double CpuPercentOfOneCore()
    {
        var now = _time.GetTimestamp();
        var cpuNow = _cpuTime();
        lock (_lock)
        {
            // The oldest point within the window; when every point is older (nobody recorded), the newest one.
            (long Timestamp, TimeSpan Cpu)? anchor = null;
            for (var i = 0; i < _count; i++)
            {
                var point = _ring[(_next - _count + i + RingSize) % RingSize];
                anchor = point;
                if (_time.GetElapsedTime(point.Timestamp, now) <= CpuWindow)
                {
                    break;
                }
            }

            if (anchor is not { } start)
            {
                return double.NaN;
            }

            var wall = _time.GetElapsedTime(start.Timestamp, now);
            return wall <= TimeSpan.Zero ? double.NaN : (cpuNow - start.Cpu) / wall * 100;
        }
    }

    /// <summary>Private and resident memory of the process, cached for <see cref="MemoryCacheTime"/>.</summary>
    public (ulong PrivateBytes, ulong WorkingSetBytes) Memory()
    {
        var now = _time.GetTimestamp();
        lock (_lock)
        {
            if (!_hasMemory || _time.GetElapsedTime(_memoryReadAt, now) >= MemoryCacheTime)
            {
                _cachedMemory = _memory();
                _memoryReadAt = now;
                _hasMemory = true;
            }

            return _cachedMemory;
        }
    }

    public void Dispose() => _process?.Dispose();

    private (long Timestamp, TimeSpan Cpu) Newest() => _ring[(_next - 1 + RingSize) % RingSize];

    private (ulong PrivateBytes, ulong WorkingSetBytes) ReadOwnMemory()
    {
        // Refresh drops the cached values; the Process object itself is kept to avoid a handle per query.
        _process!.Refresh();
        var privateBytes = (ulong)Math.Max(0, _process.PrivateMemorySize64);
        if (privateBytes == 0)
        {
            privateBytes = HelmPlatform.ReadOwnPrivateMemoryBytes();
        }

        return (privateBytes, (ulong)Math.Max(0, _process.WorkingSet64));
    }
}
