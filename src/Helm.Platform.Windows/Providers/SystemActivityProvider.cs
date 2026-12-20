using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Helm.Core.Sensors;
using Helm.Platform.Windows.Pdh;
using static Helm.Platform.Windows.Interop.NativeMethods;

namespace Helm.Platform.Windows.Providers;

/// <summary>
/// Windows-only kernel activity on the system component: context switches, system calls, page faults, and process,
/// thread and handle counts.
/// </summary>
/// <remarks>
/// <para>
/// The PDH <c>System</c> object would provide most of these, but collecting it walks every process and thread
/// (measured ~18 ms per collection with 730 processes), so the counters come from
/// <c>NtQuerySystemInformation(SystemPerformanceInformation)</c> (~1 µs) and <c>GetPerformanceInfo</c> instead.
/// <c>GetPerformanceInfo</c> also walks every process to count processes, threads and handles: measured 0.08 ms in a
/// tight loop but 0.3-0.5 ms per call at a 1 s cadence (Windows 11 26200, ~700 processes). It is the only call of it per
/// tick: the memory source reads commit and cache from cheaper queries.
/// </para>
/// <para>
/// Only the processor queue length has no cheap source: it uses PDH and is on demand (<see cref="SensorCost.High"/>).
/// Its query is opened on the first sample that needs it, so an unrequested sensor costs no PDH query.
/// </para>
/// </remarks>
[SupportedOSPlatform("windows")]
internal sealed unsafe class SystemActivityProvider : ISensorProvider
{
    private const string QueueLengthPath = @"\System\Processor Queue Length";

    // SYSTEM_PERFORMANCE_INFORMATION has grown over Windows versions; this leaves room for future growth.
    private const int PerformanceBufferLength = 1024;

    private readonly RateCounter[] _rates =
    [
        new(SpiContextSwitchesOffset, "windows/context-switches", "Context switches"),
        new(SpiSystemCallsOffset, "windows/system-calls", "System calls"),
        new(SpiPageFaultCountOffset, "windows/page-faults", "Page faults"),
        new(SpiPageReadCountOffset, "windows/hard-faults", "Hard faults (pages read)"),
    ];

    private byte* _buffer;
    private bool _hasPerformanceInformation;
    private bool _hasPerformanceInfo;
    private SensorHandle _processes;
    private SensorHandle _threads;
    private SensorHandle _handles;
    private SensorHandle _queueLength;
    private PdhQuery? _queueQuery;
    private PdhCounter? _queueCounter;
    private bool _queueUnavailable;

    public SystemActivityProvider() => _buffer = (byte*)NativeMemory.AllocZeroed(PerformanceBufferLength);

    public string Name => "windows.system";

    public TimeSpan MinimumInterval => TimeSpan.Zero;

    /// <summary>Whether the PDH query for the processor queue length is open.</summary>
    internal bool HasQueueQuery => _queueQuery is not null;

    public void Discover(ISensorRegistrar registrar)
    {
        ArgumentNullException.ThrowIfNull(registrar);
        ObjectDisposedException.ThrowIf(_buffer is null, this);
        CloseQueueQuery();
        _processes = _threads = _handles = _queueLength = default;

        // Only attaches sensors: whoever describes the machine (host info) wins over this name.
        registrar.AddComponent(new ComponentInfo(ComponentIds.System, ComponentKind.System, Environment.MachineName)
        {
            IsReference = true,
        });

        _hasPerformanceInformation = TryReadPerformanceInformation();
        foreach (ref var rate in _rates.AsSpan())
        {
            rate.Handle = _hasPerformanceInformation
                ? registrar.AddSensor(new SensorInfo(ComponentIds.System, rate.Key, rate.Name, SensorKind.Rate))
                : default;
        }

        _hasPerformanceInfo = TryReadPerformanceInfo(out _);
        if (_hasPerformanceInfo)
        {
            _processes = AddCount(registrar, "windows/processes", "Processes", SensorCost.Low);
            _threads = AddCount(registrar, "windows/threads", "Threads", SensorCost.Low);
            _handles = AddCount(registrar, "windows/handles", "Handles", SensorCost.Low);
        }

        // The System object exists on every Windows; whether PDH can read it is only known once the query is opened.
        if (_queueUnavailable)
        {
            registrar.AddDiagnostic("The processor queue length is not available: PDH could not open " +
                QueueLengthPath + ".");
        }
        else
        {
            _queueLength = AddCount(registrar, "windows/processor-queue-length", "Processor queue length",
                SensorCost.High);
        }
    }

    public SampleStatus Sample(SensorWriter writer, in SampleContext context)
    {
        // Checked before any rate advances: a topology change must leave the delta state untouched.
        var queueActive = _queueLength.IsValid && writer.IsActive(_queueLength);
        if (queueActive && _queueCounter is null && !TryOpenQueueQuery())
        {
            _queueUnavailable = true;
            return SampleStatus.TopologyChanged;
        }

        var any = false;
        if (_hasPerformanceInformation && TryReadPerformanceInformation())
        {
            any = true;
            foreach (ref var rate in _rates.AsSpan())
            {
                var raw = *(uint*)(_buffer + rate.Offset);
                var total = rate.Counter.Extend(raw, 32);
                writer.Set(rate.Handle, rate.Rate.Update(total, context));
            }
        }

        if (_hasPerformanceInfo && TryReadPerformanceInfo(out var info))
        {
            any = true;
            writer.Set(_processes, info.ProcessCount);
            writer.Set(_threads, info.ThreadCount);
            writer.Set(_handles, info.HandleCount);
        }

        if (queueActive && _queueQuery!.Collect() && _queueCounter!.TryGetValue(out var queue) && queue >= 0)
        {
            any = true;
            writer.Set(_queueLength, queue);
        }

        return any || (!_hasPerformanceInformation && !_hasPerformanceInfo) ? SampleStatus.Ok : SampleStatus.Failed;
    }

    public void Dispose()
    {
        CloseQueueQuery();
        if (_buffer is not null)
        {
            NativeMemory.Free(_buffer);
            _buffer = null;
        }
    }

    private static SensorHandle AddCount(ISensorRegistrar registrar, string key, string name, SensorCost cost) =>
        registrar.AddSensor(new SensorInfo(ComponentIds.System, key, name, SensorKind.Count, SensorRole.None, cost));

    private bool TryReadPerformanceInformation()
    {
        uint length = 0;
        return NtQuerySystemInformation(SystemPerformanceInformationClass, _buffer, PerformanceBufferLength,
            &length) >= 0 && length >= SpiMinimumLength;
    }

    private static bool TryReadPerformanceInfo(out PerformanceInformation info)
    {
        PerformanceInformation result = default;
        result.Size = (uint)sizeof(PerformanceInformation);
        var ok = K32GetPerformanceInfo(ref result, result.Size);
        info = result;
        return ok;
    }

    private bool TryOpenQueueQuery()
    {
        _queueQuery = PdhQuery.TryOpen();
        _queueCounter = _queueQuery?.TryAddCounter(QueueLengthPath);
        if (_queueCounter is null)
        {
            CloseQueueQuery();
            return false;
        }

        return true;
    }

    private void CloseQueueQuery()
    {
        _queueQuery?.Dispose();
        _queueQuery = null;
        _queueCounter = null;
    }

    /// <summary>A 32-bit kernel event counter turned into a per-second rate.</summary>
    private struct RateCounter(int offset, string key, string name)
    {
        public readonly int Offset = offset;
        public readonly string Key = key;
        public readonly string Name = name;
        public SensorHandle Handle;
        public WrappingCounter Counter;
        public CounterRate Rate;
    }
}
