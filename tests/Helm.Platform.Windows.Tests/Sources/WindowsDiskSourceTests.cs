using System.Diagnostics;
using System.Runtime.Versioning;
using Helm.Core.Platform;
using Helm.Platform.Windows.Sources;
using Xunit.Abstractions;

namespace Helm.Platform.Windows.Tests.Sources;

[SupportedOSPlatform("windows")]
public class WindowsDiskSourceTests(ITestOutputHelper output)
{
    [WindowsFact]
    public void Physical_disks_open_without_elevation_and_describe_themselves()
    {
        using var source = WindowsDiskSource.Create();
        output.WriteLine($"elevated: {Environment.IsPrivilegedProcess}; handles kept open: {source.KeptOpenCount} "
            + $"of {source.Disks.Count}");
        foreach (var disk in source.Disks)
        {
            output.WriteLine($"{disk.Key}: {disk.Name} | model {disk.Model} | {disk.CapacityBytes / 1e9:F1} GB | "
                + $"total {disk.CountsTowardTotal}");
        }

        Assert.NotEmpty(source.Disks);
        Assert.Contains(source.Disks, static d => d.Key == "PhysicalDrive0");
        Assert.All(source.Disks, static d =>
        {
            Assert.StartsWith("PhysicalDrive", d.Key, StringComparison.Ordinal);
            Assert.StartsWith("Disk ", d.Name, StringComparison.Ordinal);
            Assert.False(string.IsNullOrWhiteSpace(d.Model));
            Assert.True(d.CapacityBytes > 1_000_000_000UL);
        });
        Assert.Equal(source.Disks.Count, source.Disks.Select(static d => d.Key).Distinct().Count());
    }

    [WindowsFact]
    public void Counters_are_cumulative_and_busy_time_is_within_wall_time()
    {
        using var source = WindowsDiskSource.Create();
        var first = new DiskCounters[source.Disks.Count];
        var second = new DiskCounters[source.Disks.Count];

        Assert.Equal(DeviceReadStatus.Ok, source.Read(first));
        var start = Stopwatch.GetTimestamp();
        WriteAndFlushTempFile();
        Thread.Sleep(200);
        Assert.Equal(DeviceReadStatus.Ok, source.Read(second));
        var elapsed = (ulong)Stopwatch.GetElapsedTime(start).Ticks;

        ulong writtenBytes = 0;
        for (var i = 0; i < first.Length; i++)
        {
            output.WriteLine($"{source.Disks[i].Key}: read {first[i].ReadBytes} -> {second[i].ReadBytes}, write "
                + $"{first[i].WriteBytes} -> {second[i].WriteBytes}, ops {second[i].ReadOperations}/"
                + $"{second[i].WriteOperations}, busy +{(second[i].BusyTicks - first[i].BusyTicks) / 1e4:F1} ms of "
                + $"{elapsed / 1e4:F1} ms");
            Assert.True(second[i].ReadBytes >= first[i].ReadBytes);
            Assert.True(second[i].WriteBytes >= first[i].WriteBytes);
            Assert.True(second[i].ReadOperations >= first[i].ReadOperations);
            Assert.True(second[i].WriteOperations >= first[i].WriteOperations);
            Assert.True(second[i].BusyTicks >= first[i].BusyTicks);
            // Busy time cannot exceed the wall time between the reads (plus clock granularity).
            Assert.True(second[i].BusyTicks - first[i].BusyTicks <= elapsed + 200_000);
            writtenBytes += second[i].WriteBytes - first[i].WriteBytes;
        }

        // The temp file was flushed to some physical disk.
        Assert.True(writtenBytes >= 1 << 20, $"only {writtenBytes} bytes written across all disks");
    }

    [WindowsFact]
    public void Warm_Read_allocates_nothing()
    {
        using var source = WindowsDiskSource.Create();
        var counters = new DiskCounters[source.Disks.Count];
        var allocated = SourceTestHelpers.MeasureAllocations(() => source.Read(counters), 100);
        Assert.Equal(0, allocated);
    }

    [WindowsFact]
    public void Read_cost_is_reported()
    {
        using var source = WindowsDiskSource.Create();
        var counters = new DiskCounters[source.Disks.Count];
        source.Read(counters);
        const int reads = 100;
        var start = Stopwatch.GetTimestamp();
        for (var i = 0; i < reads; i++)
        {
            source.Read(counters);
        }

        var perRead = Stopwatch.GetElapsedTime(start).TotalMilliseconds / reads;
        output.WriteLine($"Read ({source.Disks.Count} disks): {perRead:F3} ms per read");
        Assert.True(perRead < 20);
    }

    [WindowsFact]
    public void BusyTicks_is_clock_minus_idle_time_and_never_underflows()
    {
        Assert.Equal(700UL, WindowsDiskSource.BusyTicks(1000, 300));
        Assert.Equal(0UL, WindowsDiskSource.BusyTicks(100, 300));
        Assert.Equal(0UL, WindowsDiskSource.BusyTicks(100, -5));
    }

    [Theory]
    // Thunderbolt / USB4 NVMe enclosure: PCIe tunnel, NVMe bus, fixed media, but hot-pluggable.
    [InlineData(false, 0x11, true, false, true)]
    // eSATA: SATA bus on a hot-plug port.
    [InlineData(false, 0x0B, true, false, true)]
    // IEEE 1394 bus, even when the hotplug query fails.
    [InlineData(false, 0x04, false, false, true)]
    // Media removable per hotplug info only.
    [InlineData(false, 0x0B, false, true, true)]
    [InlineData(false, 0x07, false, false, true)] // USB
    [InlineData(true, 0x0B, false, false, true)] // descriptor says removable
    [InlineData(false, 0x11, false, false, false)] // internal NVMe
    [InlineData(false, 0x0B, false, false, false)] // internal SATA without hot-plug port
    public void Hot_pluggable_drives_are_opened_per_read(bool removableMedia, int busType, bool deviceHotplug,
        bool mediaRemovable, bool expected) =>
        Assert.Equal(expected, WindowsDiskSource.OpensPerRead(removableMedia, busType, deviceHotplug, mediaRemovable));

    [WindowsFact]
    public void FormatModel_drops_generic_bus_vendors()
    {
        Assert.Equal("Samsung SSD 990 PRO 2TB", WindowsDiskSource.FormatModel("NVMe", "Samsung SSD 990 PRO 2TB "));
        Assert.Equal("Samsung SSD 860 EVO", WindowsDiskSource.FormatModel(null, "Samsung SSD 860 EVO"));
        Assert.Equal("WDC WD40EFRX", WindowsDiskSource.FormatModel("WDC", "WDC WD40EFRX"));
        Assert.Equal("Generic MassStorage", WindowsDiskSource.FormatModel("Generic ", "MassStorage"));
        Assert.Equal("Kingston", WindowsDiskSource.FormatModel("Kingston", "  "));
        Assert.Null(WindowsDiskSource.FormatModel(" ", null));
    }

    private static void WriteAndFlushTempFile()
    {
        var path = Path.Combine(Path.GetTempPath(), $"helm-disk-test-{Guid.NewGuid():N}.bin");
        try
        {
            using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096,
                       FileOptions.WriteThrough))
            {
                var data = new byte[4 << 20];
                Random.Shared.NextBytes(data);
                stream.Write(data);
                stream.Flush(flushToDisk: true);
            }
        }
        finally
        {
            File.Delete(path);
        }
    }
}
