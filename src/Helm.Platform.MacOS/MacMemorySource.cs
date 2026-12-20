using System.Runtime.Versioning;
using Helm.Core.Platform;
using Helm.Platform.MacOS.Interop;

namespace Helm.Platform.MacOS;

/// <summary>
/// Physical memory from <c>hw.memsize</c> and <c>host_statistics64(HOST_VM_INFO64)</c>, swap from
/// <c>vm.swapusage</c>. "Used" follows Activity Monitor (see <see cref="MacMemoryMath"/>). macOS has no commit
/// charge, so the commit fields are not supported.
/// </summary>
[SupportedOSPlatform("macos")]
internal sealed unsafe class MacMemorySource : IMemorySource
{
    private readonly uint _host;
    private readonly ulong _pageSize;
    private readonly ulong _total;
    private readonly int[]? _swapMib;

    public MacMemorySource()
    {
        _host = MachPorts.Host;
        if (!Sysctl.TryGetUInt64("hw.memsize\0"u8, out _total) || _total == 0)
        {
            throw new InvalidOperationException("sysctl hw.memsize is not readable.");
        }

        // VM statistics count kernel pages. host_page_size returns the kernel page size, which differs from the
        // process page size for x86_64 processes under Rosetta (4 KiB process pages, 16 KiB kernel pages).
        nuint pageSize = 0;
        if (NativeMethods.HostPageSize(_host, &pageSize) != NativeMethods.KernSuccess || pageSize == 0)
        {
            throw new InvalidOperationException("host_page_size failed.");
        }

        _pageSize = pageSize;
        if (!TryReadVm(out _))
        {
            throw new InvalidOperationException("host_statistics64(HOST_VM_INFO64) failed.");
        }

        _swapMib = Sysctl.GetMib("vm.swapusage\0"u8);
        if (_swapMib is not null && !Sysctl.TryGetStruct<XswUsage>(_swapMib, out _))
        {
            _swapMib = null;
        }

        SupportedFields = MemoryFields.Total | MemoryFields.Available | MemoryFields.Used | MemoryFields.Cached |
            (_swapMib is null ? MemoryFields.None : MemoryFields.SwapTotal | MemoryFields.SwapUsed);
    }

    public MemoryFields SupportedFields { get; }

    public bool TryRead(out MemoryReading reading)
    {
        reading = default;
        if (!TryReadVm(out var vm))
        {
            return false;
        }

        XswUsage swap = default;
        if (_swapMib is not null && !Sysctl.TryGetStruct(_swapMib, out swap))
        {
            // Swap is a declared field: writing zero would invent a value, so the whole reading is unavailable.
            return false;
        }

        reading = MacMemoryMath.ToReading(vm, _pageSize, _total);
        if (_swapMib is not null)
        {
            reading.SwapTotal = swap.Total;
            reading.SwapUsed = swap.Used;
        }

        return true;
    }

    private bool TryReadVm(out VmStatistics64 vm)
    {
        VmStatistics64 buffer = default;
        var count = VmStatistics64.Rev2Count;
        var ok = NativeMethods.HostStatistics64(_host, NativeMethods.HostVmInfo64, &buffer, &count) ==
            NativeMethods.KernSuccess && count >= VmStatistics64.Rev1Count;
        vm = buffer;
        return ok;
    }
}

/// <summary>Activity Monitor's memory figures from <c>vm_statistics64</c>. Pure, so it is tested on any OS.</summary>
internal static class MacMemoryMath
{
    /// <summary>
    /// App memory = anonymous pages that are not purgeable; Wired = <c>wire_count</c>; Compressed =
    /// <c>compressor_page_count</c> (pages the compressor occupies, not the uncompressed size). Used is their sum,
    /// Available = total - used, Cached ("Cached Files") = file-backed plus purgeable pages.
    /// </summary>
    public static MemoryReading ToReading(in VmStatistics64 vm, ulong pageSize, ulong totalBytes)
    {
        var app = vm.InternalPageCount >= vm.PurgeableCount ? (ulong)vm.InternalPageCount - vm.PurgeableCount : 0;
        var usedPages = app + vm.WireCount + vm.CompressorPageCount;
        var used = Math.Min(usedPages * pageSize, totalBytes);
        return new MemoryReading
        {
            Total = totalBytes,
            Used = used,
            Available = totalBytes - used,
            Cached = ((ulong)vm.ExternalPageCount + vm.PurgeableCount) * pageSize,
        };
    }
}
