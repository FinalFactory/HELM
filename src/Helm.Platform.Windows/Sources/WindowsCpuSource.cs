using System.Buffers.Binary;
using System.Runtime.Versioning;
using Helm.Core.Platform;
using Microsoft.Win32;
using static Helm.Platform.Windows.Interop.NativeMethods;

namespace Helm.Platform.Windows.Sources;

/// <summary>
/// Per-logical-processor CPU times from <c>NtQuerySystemInformationEx(SystemProcessorPerformanceInformation)</c>,
/// queried once per processor group so machines with more than 64 logical processors are covered.
/// </summary>
/// <remarks>
/// Field mapping. Windows reports per processor: IdleTime, KernelTime, UserTime, DpcTime and InterruptTime, all in
/// 100 ns. KernelTime includes IdleTime, DpcTime and InterruptTime. Verified on Windows 11 26200 (Ryzen 9 9950X3D,
/// 7.3 h uptime): per processor, KernelTime + UserTime matched the unbiased interrupt time since boot within 0.6 s,
/// while adding DpcTime + InterruptTime overshot it by their total, 367 s on average (see
/// <c>WindowsCpuSourceTests.KernelTime_includes_idle_dpc_and_interrupt_time</c>). So the disjoint fields are
/// System = Kernel - Idle - Dpc - Interrupt, Idle, User, Irq = Interrupt, SoftIrq = Dpc. The subtraction saturates
/// at zero because the counters are updated at slightly different moments.
/// </remarks>
[SupportedOSPlatform("windows")]
internal sealed unsafe class WindowsCpuSource : ICpuSource
{
    private readonly SystemProcessorPerformanceInfo[] _buffer;

    private WindowsCpuSource(ProcessorGroups groups, CpuInfo info, int bufferEntries)
    {
        Groups = groups;
        Info = info;
        _buffer = new SystemProcessorPerformanceInfo[bufferEntries];
    }

    public CpuInfo Info { get; }

    public CpuTimeFields SupportedFields =>
        CpuTimeFields.User | CpuTimeFields.System | CpuTimeFields.Idle | CpuTimeFields.Irq | CpuTimeFields.SoftIrq;

    /// <summary>Processor numbering shared with <see cref="WindowsCpuFrequencySource"/>.</summary>
    public ProcessorGroups Groups { get; }

    public static WindowsCpuSource Create()
    {
        var groups = ProcessorGroups.Query();
        var (cores, packages) = ReadTopology(groups);
        var (model, vendor) = ReadProcessorNames();
        var info = new CpuInfo(model, vendor, groups.LogicalProcessorCount, cores, packages);

        // Size the buffer for the largest group the hardware could bring online, so a query never fails on length.
        var entries = groups.MaxGroupSize;
        for (var group = 0; group < groups.GroupCount; group++)
        {
            entries = Math.Max(entries, (int)GetMaximumProcessorCount((ushort)group));
        }

        var source = new WindowsCpuSource(groups, info, entries);
        Span<CpuTimes> probe = new CpuTimes[groups.LogicalProcessorCount];
        if (!source.TryReadTimes(probe))
        {
            throw new InvalidOperationException(
                "NtQuerySystemInformation(SystemProcessorPerformanceInformation) failed.");
        }

        return source;
    }

    public bool TryReadTimes(Span<CpuTimes> perProcessor)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(perProcessor.Length, Groups.LogicalProcessorCount,
            nameof(perProcessor));
        var any = false;
        for (var group = 0; group < Groups.GroupCount; group++)
        {
            var target = perProcessor.Slice(Groups.GetOffset(group), Groups.GetCount(group));
            var read = ReadGroup(group);
            if (read < 0)
            {
                target.Clear();
                continue;
            }

            any = true;
            for (var i = 0; i < target.Length; i++)
            {
                // A processor the OS did not report is offline: all zeros, as the contract asks.
                target[i] = i < read ? Map(_buffer[i]) : default;
            }
        }

        return any;
    }

    /// <summary>Converts one Windows record into disjoint <see cref="CpuTimes"/> (see the class remarks).</summary>
    internal static CpuTimes Map(in SystemProcessorPerformanceInfo raw)
    {
        var idle = NonNegative(raw.IdleTime);
        var kernel = NonNegative(raw.KernelTime);
        var dpc = NonNegative(raw.DpcTime);
        var interrupt = NonNegative(raw.InterruptTime);
        var notSystem = idle + dpc + interrupt;
        return new CpuTimes
        {
            User = NonNegative(raw.UserTime),
            System = kernel > notSystem ? kernel - notSystem : 0,
            Idle = idle,
            Irq = interrupt,
            SoftIrq = dpc,
        };
    }

    /// <summary>
    /// Parses a <c>GetLogicalProcessorInformationEx(RelationAll)</c> buffer: the number of physical cores and the
    /// package of each logical processor (null when there is only one package).
    /// </summary>
    internal static (int Cores, int[]? PackageOfProcessor) ParseTopology(ReadOnlySpan<byte> buffer,
        ProcessorGroups groups)
    {
        var cores = 0;
        var package = -1;
        var packageOf = new int[groups.LogicalProcessorCount];
        var processors = new List<int>();
        var offset = 0;
        while (offset + 8 <= buffer.Length)
        {
            var entry = buffer[offset..];
            var relationship = BinaryPrimitives.ReadInt32LittleEndian(entry);
            var size = (int)BinaryPrimitives.ReadUInt32LittleEndian(entry[4..]);
            if (size < 8 || size > entry.Length)
            {
                break;
            }

            if (relationship == RelationProcessorCore)
            {
                cores++;
            }
            else if (relationship == RelationProcessorPackage)
            {
                package++;
                processors.Clear();
                groups.AddProcessors(entry[..size], processors);
                foreach (var index in processors)
                {
                    packageOf[index] = package;
                }
            }

            offset += size;
        }

        return (cores, package > 0 ? packageOf : null);
    }

    private int ReadGroup(int group)
    {
        var groupNumber = (ushort)group;
        uint returned = 0;
        var length = (uint)(_buffer.Length * sizeof(SystemProcessorPerformanceInfo));
        int status;
        fixed (SystemProcessorPerformanceInfo* buffer = _buffer)
        {
            status = NtQuerySystemInformationEx(SysInfoClassProcessorPerformance, &groupNumber, sizeof(ushort),
                buffer, length, &returned);
            if (status < 0 && Groups.GroupCount == 1)
            {
                // Without processor groups the plain query returns the same (only) group.
                status = NtQuerySystemInformation(SysInfoClassProcessorPerformance, buffer, length, &returned);
            }
        }

        return status < 0 ? -1 : (int)(returned / (uint)sizeof(SystemProcessorPerformanceInfo));
    }

    private static (int Cores, int[]? PackageOfProcessor) ReadTopology(ProcessorGroups groups) =>
        ProcessorGroups.QueryRelationships(RelationAll) is { } buffer
            ? ParseTopology(buffer, groups)
            : (0, null); // Unknown topology: no core count, every processor in package 0.

    private static (string Model, string Vendor) ReadProcessorNames()
    {
        using var key = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
        var model = (key?.GetValue("ProcessorNameString") as string)?.Trim() ?? "";
        var vendor = (key?.GetValue("VendorIdentifier") as string)?.Trim() ?? "";
        return (model, vendor);
    }

    private static ulong NonNegative(long value) => value > 0 ? (ulong)value : 0;
}
