using System.Runtime.Versioning;
using Helm.Core.Platform;
using Helm.Core.Sensors;
using Helm.Platform.MacOS.Interop;

namespace Helm.Platform.MacOS;

/// <summary>
/// Per-processor CPU ticks from <c>host_processor_info(PROCESSOR_CPU_LOAD_INFO)</c>.
/// </summary>
/// <remarks>
/// <para>
/// Each processor reports <c>cpu_ticks[CPU_STATE_MAX]</c> as <c>unsigned int</c> (osfmk/mach/processor_info.h), in
/// the order user, system, idle, nice (osfmk/mach/machine.h). The 32-bit tick counters wrap after about 497 days of
/// time in one state at 100 Hz, so every field goes through a <see cref="WrappingCounter"/>.
/// </para>
/// <para>
/// No clock source is registered: Apple Silicon has no public API for the current core clock, and Intel's
/// <c>hw.cpufrequency</c> is the nominal frequency, not the current one.
/// </para>
/// </remarks>
[SupportedOSPlatform("macos")]
internal sealed unsafe class MacCpuSource : ICpuSource
{
    private readonly uint _host;
    private readonly uint _task;
    private readonly WrappingCounter[] _ticks;

    public MacCpuSource()
    {
        _host = MachPorts.Host;
        _task = MachPorts.Task;

        var processors = ReadProcessorCount(_host, _task);
        Info = ReadInfo(processors);
        _ticks = new WrappingCounter[processors * NativeMethods.CpuStateMax];
    }

    public CpuInfo Info { get; }

    public CpuTimeFields SupportedFields =>
        CpuTimeFields.User | CpuTimeFields.Nice | CpuTimeFields.System | CpuTimeFields.Idle;

    public bool TryReadTimes(Span<CpuTimes> perProcessor)
    {
        uint processorCount = 0;
        int* info = null;
        uint infoCount = 0;
        if (NativeMethods.HostProcessorInfo(_host, NativeMethods.ProcessorCpuLoadInfo, &processorCount, &info,
                &infoCount) != NativeMethods.KernSuccess || info is null)
        {
            return false;
        }

        try
        {
            var reported = (int)Math.Min(processorCount, infoCount / (uint)NativeMethods.CpuStateMax);
            var count = Math.Min(Math.Min(reported, perProcessor.Length), _ticks.Length / NativeMethods.CpuStateMax);
            var ticks = new ReadOnlySpan<uint>(info, reported * NativeMethods.CpuStateMax);
            const int stride = NativeMethods.CpuStateMax;
            for (var cpu = 0; cpu < count; cpu++)
            {
                perProcessor[cpu] = MachCpuTicks.ToCpuTimes(ticks.Slice(cpu * stride, stride),
                    _ticks.AsSpan(cpu * stride, stride));
            }

            // Processors the kernel did not report this time are offline: all zeros, as ICpuSource requires.
            perProcessor[count..].Clear();
            return count > 0;
        }
        finally
        {
            // The array is out-of-line memory the kernel mapped into our task; it must be released every call.
            // Failure would mean the region is already gone; there is nothing else to free.
            _ = NativeMethods.VmDeallocate(_task, (nuint)info, (nuint)infoCount * sizeof(int));
        }
    }

    private static int ReadProcessorCount(uint host, uint task)
    {
        uint processorCount = 0;
        int* info = null;
        uint infoCount = 0;
        var result = NativeMethods.HostProcessorInfo(host, NativeMethods.ProcessorCpuLoadInfo, &processorCount, &info,
            &infoCount);
        if (result != NativeMethods.KernSuccess || info is null)
        {
            throw new InvalidOperationException($"host_processor_info failed with kern_return_t {result}.");
        }

        _ = NativeMethods.VmDeallocate(task, (nuint)info, (nuint)infoCount * sizeof(int));
        if (processorCount == 0)
        {
            throw new InvalidOperationException("host_processor_info reported no processors.");
        }

        return (int)processorCount;
    }

    private static CpuInfo ReadInfo(int processors)
    {
        var model = Sysctl.GetString("machdep.cpu.brand_string\0"u8) ?? string.Empty;
        var physical = Sysctl.TryGetUInt64("hw.physicalcpu\0"u8, out var cores) ? (int)cores : 0;

        // hw.optional.arm64 is 1 on Apple Silicon, also for x86_64 processes under Rosetta; Intel Macs lack it.
        var appleSilicon = Sysctl.TryGetUInt64("hw.optional.arm64\0"u8, out var arm64) && arm64 == 1;
        var vendor = appleSilicon ? "Apple" : Sysctl.GetString("machdep.cpu.vendor\0"u8) ?? string.Empty;

        // host_processor_info numbers all processors the kernel knows. No public API maps a logical processor to a
        // package (only the old dual-socket Mac Pros had hw.packages > 1), so everything stays in package 0.
        return new CpuInfo(model, vendor, processors, physical);
    }
}

/// <summary>Mach CPU tick conversion. Pure, so it is tested on any OS.</summary>
internal static class MachCpuTicks
{
    /// <summary>
    /// Maps one processor's <c>cpu_ticks</c> to <see cref="CpuTimes"/>, extending each 32-bit counter.
    /// </summary>
    public static CpuTimes ToCpuTimes(ReadOnlySpan<uint> ticks, Span<WrappingCounter> extenders) => new()
    {
        User = extenders[NativeMethods.CpuStateUser].Extend(ticks[NativeMethods.CpuStateUser], 32),
        System = extenders[NativeMethods.CpuStateSystem].Extend(ticks[NativeMethods.CpuStateSystem], 32),
        Idle = extenders[NativeMethods.CpuStateIdle].Extend(ticks[NativeMethods.CpuStateIdle], 32),
        Nice = extenders[NativeMethods.CpuStateNice].Extend(ticks[NativeMethods.CpuStateNice], 32),
    };
}
