using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Helm.Core.Platform;
using static Helm.Platform.Windows.Interop.NativeMethods;

namespace Helm.Platform.Windows.Sources;

/// <summary>
/// Physical memory from <c>GlobalMemoryStatusEx</c>, commit from <c>NtQuerySystemInformation(SystemPerformanceInformation)</c>,
/// the file cache from <c>NtQuerySystemInformation(SystemFileCacheInformation)</c>, and page files (Windows' swap) from
/// <c>NtQuerySystemInformation(SystemPageFileInformation)</c>.
/// </summary>
/// <remarks>
/// <para>
/// "Used" is not reported: the core derives total minus available, which is Task Manager's "In use" figure.
/// "Cached" is the system file cache including its transition pages, the figure <c>GetPerformanceInfo</c> reports as
/// <c>SystemCache</c>.
/// </para>
/// <para>
/// Why not <c>GetPerformanceInfo</c>: it also counts processes, threads and handles by walking every process (measured
/// 0.08 ms in a tight loop and 0.3-0.5 ms per call at a 1 s cadence on Windows 11 26200 with ~700 processes), while the
/// two queries above cost about a microsecond each. Their values match <c>GetPerformanceInfo</c> exactly (see
/// <c>WindowsMemorySourceTests.Values_match_GetPerformanceInfo</c>).
/// </para>
/// </remarks>
[SupportedOSPlatform("windows")]
internal sealed unsafe class WindowsMemorySource : IMemorySource
{
    // SYSTEM_PERFORMANCE_INFORMATION has grown over Windows versions; this leaves room for future growth.
    private const int PerformanceBufferLength = 1024;

    private readonly byte[] _performanceBuffer = new byte[PerformanceBufferLength];
    private byte[] _pageFileBuffer = new byte[1024];

    public MemoryFields SupportedFields =>
        MemoryFields.Total | MemoryFields.Available | MemoryFields.Cached | MemoryFields.SwapTotal |
        MemoryFields.SwapUsed | MemoryFields.CommitTotal | MemoryFields.CommitLimit;

    public static WindowsMemorySource Create()
    {
        var source = new WindowsMemorySource();
        if (!source.TryRead(out _))
        {
            throw new InvalidOperationException(
                "GlobalMemoryStatusEx, the system performance and file cache queries or the page file query failed.");
        }

        return source;
    }

    public bool TryRead(out MemoryReading reading)
    {
        reading = default;
        var status = new MemoryStatusEx { Length = (uint)sizeof(MemoryStatusEx) };
        if (!GlobalMemoryStatusEx(ref status) ||
            !TryReadCommit(out var commitPages, out var commitLimitPages) ||
            !TryReadFileCache(out var cachePages) ||
            !TryReadPageFiles(out var swapTotalPages, out var swapUsedPages))
        {
            return false;
        }

        var pageSize = (ulong)Environment.SystemPageSize;
        reading.Total = status.TotalPhys;
        reading.Available = status.AvailPhys;
        reading.Cached = cachePages * pageSize;
        reading.CommitTotal = commitPages * pageSize;
        reading.CommitLimit = commitLimitPages * pageSize;
        reading.SwapTotal = swapTotalPages * pageSize;
        reading.SwapUsed = swapUsedPages * pageSize;
        return true;
    }

    /// <summary>Committed pages and the commit limit from <c>SYSTEM_PERFORMANCE_INFORMATION</c>.</summary>
    private bool TryReadCommit(out ulong committed, out ulong limit)
    {
        committed = limit = 0;
        uint length = 0;
        int status;
        fixed (byte* buffer = _performanceBuffer)
        {
            status = NtQuerySystemInformation(SystemPerformanceInformationClass, buffer, PerformanceBufferLength,
                &length);
        }

        if (status < 0 || length < SpiMinimumLength)
        {
            return false;
        }

        committed = BinaryPrimitives.ReadUInt32LittleEndian(_performanceBuffer.AsSpan(SpiCommittedPagesOffset));
        limit = BinaryPrimitives.ReadUInt32LittleEndian(_performanceBuffer.AsSpan(SpiCommitLimitOffset));
        return limit > 0;
    }

    private static bool TryReadFileCache(out ulong pages)
    {
        SystemFileCacheInfo info;
        uint length = 0;
        var ok = NtQuerySystemInformation(SysInfoClassFileCache, &info, (uint)sizeof(SystemFileCacheInfo), &length) >= 0 &&
            length >= (uint)sizeof(SystemFileCacheInfo);
        pages = ok ? info.CurrentSizeIncludingTransitionInPages : 0;
        return ok;
    }

    /// <summary>Sums all page files. No page file is a valid configuration and reads as zero.</summary>
    private bool TryReadPageFiles(out ulong totalPages, out ulong usedPages)
    {
        totalPages = 0;
        usedPages = 0;
        for (var attempt = 0; attempt < 4; attempt++)
        {
            uint returned = 0;
            int status;
            fixed (byte* buffer = _pageFileBuffer)
            {
                status = NtQuerySystemInformation(SysInfoClassPageFile, buffer, (uint)_pageFileBuffer.Length,
                    &returned);
            }

            if (status == StatusInfoLengthMismatch)
            {
                // Grows only when page files are added; steady-state reads reuse the buffer.
                _pageFileBuffer = new byte[Math.Max(_pageFileBuffer.Length * 2, (int)returned)];
                continue;
            }

            if (status < 0)
            {
                return false;
            }

            var content = _pageFileBuffer.AsSpan(0, (int)Math.Min(returned, (uint)_pageFileBuffer.Length));
            var offset = 0;
            while (offset + sizeof(SystemPageFileInfoHead) <= content.Length)
            {
                var head = MemoryMarshal.Read<SystemPageFileInfoHead>(content[offset..]);
                totalPages += head.TotalSize;
                usedPages += head.TotalInUse;
                if (head.NextEntryOffset == 0)
                {
                    return true;
                }

                offset += (int)head.NextEntryOffset;
            }

            return true;
        }

        return false;
    }
}
