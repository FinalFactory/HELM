using Helm.Core.Platform;
using Helm.Platform.Linux.Sources;

namespace Helm.Platform.Linux.Tests.Sources;

public sealed class LinuxDiskSourceTests
{
    private const ulong Sector = 512;
    private const ulong TicksPerMs = 10_000;

    [Fact]
    public void Lists_whole_disks_and_volumes_but_not_partitions_or_pseudo_devices()
    {
        using var source = LinuxDiskSource.TryCreate(FixtureTree.Captured("server"));

        Assert.NotNull(source);
        // Excluded: partitions (nvme0n1p1, sda1), sdb (size 0), sr0, loop0, zram0. Without persistent identifiers
        // in the fixture the keys fall back to kernel names; the dm volume is keyed by its mapper name.
        Assert.Equal(["nvme0n1", "sda", "vg0-root", "md0"], source.Disks.Select(d => d.Key));
        Assert.Equal(["nvme0n1", "sda", "vg0-root", "md0"], source.Disks.Select(d => d.Name));
        Assert.Equal(["Samsung SSD 990 PRO 2TB", "ST4000DM004-2CV104", null, null], source.Disks.Select(d => d.Model));
        Assert.Equal([3907029168 * Sector, 7814037168 * Sector, 3900000000 * Sector, 1000000 * Sector],
            source.Disks.Select(d => d.CapacityBytes));
        // Device-mapper and RAID volumes are already counted on their member disks.
        Assert.Equal([true, true, false, false], source.Disks.Select(d => d.CountsTowardTotal));
        Assert.Equal(DiskCounterFields.Bytes | DiskCounterFields.Operations | DiskCounterFields.BusyTime,
            source.SupportedFields);
    }

    [Fact]
    public void Counters_are_exact_for_current_and_old_diskstats_formats()
    {
        using var source = LinuxDiskSource.TryCreate(FixtureTree.Captured("server"));
        Assert.NotNull(source);
        var counters = new DiskCounters[source.Disks.Count];

        Assert.Equal(DeviceReadStatus.Ok, source.Read(counters));

        // nvme0n1 1000 10 2048 500 2000 20 4096 700 0 1234 1500 0 0 0 0 30 40 (17 fields)
        Assert.Equal(Counters(2048 * Sector, 4096 * Sector, 1000, 2000, 1234 * TicksPerMs), counters[0]);
        // sda 5 0 40 7 6 0 80 9 0 4294967295 16 (11 fields, pre-4.18 kernels)
        Assert.Equal(Counters(40 * Sector, 80 * Sector, 5, 6, 4294967295UL * TicksPerMs), counters[1]);
        // dm-0 700 0 1400 300 1500 0 3000 500 0 900 …
        Assert.Equal(Counters(1400 * Sector, 3000 * Sector, 700, 1500, 900 * TicksPerMs), counters[2]);
    }

    [Fact]
    public void Busy_time_continues_across_the_32_bit_wrap()
    {
        using var tree = FixtureTree.CopyOf("server");
        using var source = LinuxDiskSource.TryCreate(tree.Options);
        Assert.NotNull(source);
        var counters = new DiskCounters[source.Disks.Count];
        Assert.Equal(DeviceReadStatus.Ok, source.Read(counters));

        // io_ticks is printed as a 32-bit millisecond count: 4294967295 -> 99 is 100 ms later, not a reset.
        Replace(tree, "proc/diskstats", "0 4294967295 16", "0 99 16");

        Assert.Equal(DeviceReadStatus.Ok, source.Read(counters));
        Assert.Equal((4294967296UL + 99) * TicksPerMs, counters[1].BusyTicks);
    }

    [Fact]
    public void Captured_wsl_machine_lists_its_virtual_disks()
    {
        using var source = LinuxDiskSource.TryCreate(FixtureTree.Captured("wsl"));

        Assert.NotNull(source);
        Assert.Equal(["sda", "sdb", "sdc", "sdd", "sde", "sdf"], source.Disks.Select(d => d.Key));
        Assert.All(source.Disks, d => Assert.Equal("Virtual Disk", d.Model));
        Assert.All(source.Disks, d => Assert.True(d.CountsTowardTotal));
        Assert.Equal(730960 * Sector, source.Disks[0].CapacityBytes);

        var counters = new DiskCounters[source.Disks.Count];
        Assert.Equal(DeviceReadStatus.Ok, source.Read(counters));
        // sdf 10834 12650 2229738 76573 47052 73876 13992672 70594 0 65152 …
        Assert.Equal(Counters(2229738 * Sector, 13992672 * Sector, 10834, 47052, 65152 * TicksPerMs), counters[5]);
    }

    [Fact]
    public void Added_disk_reports_changed_then_reads_with_the_new_list()
    {
        using var tree = FixtureTree.CopyOf("server");
        using var source = LinuxDiskSource.TryCreate(tree.Options);
        Assert.NotNull(source);
        var before = source.Disks;
        Assert.Equal(DeviceReadStatus.Ok, source.Read(new DiskCounters[before.Count]));
        Assert.Same(before, source.Disks); // Stable until Changed.

        tree.Write("sys/block/sdc/size", "1000\n");
        Replace(tree, "proc/diskstats", "   8      16 sdb",
            "   8      32 sdc 7 0 14 1 8 0 16 1 0 5 2\n   8      16 sdb");

        Assert.Equal(DeviceReadStatus.Changed, source.Read(new DiskCounters[before.Count]));
        Assert.NotSame(before, source.Disks);
        Assert.Equal(["nvme0n1", "sda", "sdc", "vg0-root", "md0"], source.Disks.Select(d => d.Key));

        var counters = new DiskCounters[source.Disks.Count];
        Assert.Equal(DeviceReadStatus.Ok, source.Read(counters));
        Assert.Equal(Counters(14 * Sector, 16 * Sector, 7, 8, 5 * TicksPerMs), counters[2]);
        Assert.Equal(1000 * Sector, source.Disks[2].CapacityBytes);
    }

    [Fact]
    public void Removed_disk_reports_changed_then_reads_with_the_new_list()
    {
        using var tree = FixtureTree.CopyOf("server");
        using var source = LinuxDiskSource.TryCreate(tree.Options);
        Assert.NotNull(source);
        Assert.Equal(DeviceReadStatus.Ok, source.Read(new DiskCounters[source.Disks.Count]));

        RemoveLines(tree, "proc/diskstats", " sda ", " sda1 ");

        Assert.Equal(DeviceReadStatus.Changed, source.Read(new DiskCounters[4]));
        Assert.Equal(["nvme0n1", "vg0-root", "md0"], source.Disks.Select(d => d.Key));
        Assert.Equal(DeviceReadStatus.Ok, source.Read(new DiskCounters[3]));
    }

    [Fact]
    public void Removing_the_last_line_is_detected()
    {
        using var tree = FixtureTree.CopyOf("server");
        using var source = LinuxDiskSource.TryCreate(tree.Options);
        Assert.NotNull(source);

        RemoveLines(tree, "proc/diskstats", " zram0 ");

        // zram0 is not listed, but the table changed; the rediscovered list is the same.
        Assert.Equal(DeviceReadStatus.Changed, source.Read(new DiskCounters[4]));
        Assert.Equal(["nvme0n1", "sda", "vg0-root", "md0"], source.Disks.Select(d => d.Key));
    }

    [Fact]
    public void Disks_are_keyed_by_persistent_identifiers_and_named_by_kernel_name()
    {
        using var tree = FixtureTree.CopyOf("server")
            .Write("sys/block/nvme0n1/wwid", "eui.0025385b71b0dead\n")
            .Write("sys/block/sda/device/wwid", "t10.ATA     ST4000DM004-2CV104                          ZFN0ABCD\n")
            .Write("sys/block/dm-0/dm/uuid", "LVM-Abc123\n")
            .Write("sys/block/md0/md/uuid", "8f1a2b3c:4d5e6f70:81928374:65748392\n");
        using var source = LinuxDiskSource.TryCreate(tree.Options);

        Assert.NotNull(source);
        Assert.Equal(["eui.0025385b71b0dead", "t10.ATA-ST4000DM004-2CV104-ZFN0ABCD", "LVM-Abc123",
            "8f1a2b3c:4d5e6f70:81928374:65748392"], source.Disks.Select(d => d.Key));
        Assert.Equal(["nvme0n1", "sda", "vg0-root", "md0"], source.Disks.Select(d => d.Name));
    }

    [Fact]
    public void Serial_and_model_key_disks_without_a_wwid()
    {
        using var tree = FixtureTree.CopyOf("server")
            .Write("sys/block/nvme0n1/device/serial", "S6B0NL0T123456     \n");
        using var source = LinuxDiskSource.TryCreate(tree.Options);

        Assert.NotNull(source);
        Assert.Equal("Samsung-SSD-990-PRO-2TB-S6B0NL0T123456", source.Disks[0].Key);
    }

    [Fact]
    public void Hidden_multipath_paths_are_skipped_and_stacked_volumes_do_not_count_toward_totals()
    {
        using var tree = FixtureTree.CopyOf("server")
            .Write("sys/block/nvme0c1n1/size", "3907029168\n")
            .Write("sys/block/nvme0c1n1/hidden", "1\n")
            .Write("sys/block/bcache0/size", "1000\n")
            .Write("sys/block/bcache0/slaves/sda1", "")
            .Write("sys/block/zd0/size", "2000\n");
        Replace(tree, "proc/diskstats", " 253       0 dm-0",
            " 259       5 nvme0c1n1 1000 10 2048 500 2000 20 4096 700 0 1234 1500 0 0 0 0 30 40\n" +
            " 252     128 bcache0 1 0 2 0 3 0 4 0 0 5 5\n" +
            " 230       0 zd0 1 0 2 0 3 0 4 0 0 5 5\n" +
            " 253       0 dm-0");
        using var source = LinuxDiskSource.TryCreate(tree.Options);

        Assert.NotNull(source);
        Assert.Equal(["nvme0n1", "sda", "bcache0", "zd0", "vg0-root", "md0"], source.Disks.Select(d => d.Key));
        Assert.Equal([true, true, false, false, false, false], source.Disks.Select(d => d.CountsTowardTotal));
        Assert.Equal(DeviceReadStatus.Ok, source.Read(new DiskCounters[source.Disks.Count]));
    }

    [Fact]
    public void A_table_change_keeps_the_wrap_state_of_disks_that_stayed()
    {
        // The sampler re-reads in the same tick after Changed and computes rates against the previous values, so a
        // disk that stayed must continue its widened counter instead of starting over.
        using var tree = FixtureTree.CopyOf("server");
        using var source = LinuxDiskSource.TryCreate(tree.Options);
        Assert.NotNull(source);
        var counters = new DiskCounters[4];
        Assert.Equal(DeviceReadStatus.Ok, source.Read(counters));
        Replace(tree, "proc/diskstats", "0 4294967295 16", "0 99 16");
        Assert.Equal(DeviceReadStatus.Ok, source.Read(counters));
        Assert.Equal((4294967296UL + 99) * TicksPerMs, counters[1].BusyTicks);

        tree.Write("sys/block/sdc/size", "1000\n");
        Replace(tree, "proc/diskstats", "0 99 16", "0 199 16");
        Replace(tree, "proc/diskstats", "   8      16 sdb",
            "   8      32 sdc 7 0 14 1 8 0 16 1 0 5 2\n   8      16 sdb");

        Assert.Equal(DeviceReadStatus.Changed, source.Read(counters));
        counters = new DiskCounters[source.Disks.Count];
        Assert.Equal(DeviceReadStatus.Ok, source.Read(counters));
        Assert.Equal("sda", source.Disks[1].Key);
        Assert.Equal((4294967296UL + 199) * TicksPerMs, counters[1].BusyTicks);
    }

    [Fact]
    public void Truncated_line_of_a_listed_disk_fails_instead_of_reporting_zero()
    {
        using var tree = FixtureTree.CopyOf("server");
        using var source = LinuxDiskSource.TryCreate(tree.Options);
        Assert.NotNull(source);

        Replace(tree, "proc/diskstats", "sda 5 0 40 7 6 0 80 9 0 4294967295 16", "sda 5 0 40");

        Assert.Equal(DeviceReadStatus.Failed, source.Read(new DiskCounters[4]));
    }

    [Fact]
    public void Missing_diskstats_yields_no_source()
    {
        using var tree = FixtureTree.Empty();
        Assert.Null(LinuxDiskSource.TryCreate(tree.Options));
    }

    [Fact]
    public void Warm_reads_do_not_allocate()
    {
        using var source = LinuxDiskSource.TryCreate(FixtureTree.Captured("wsl"));
        Assert.NotNull(source);
        var counters = new DiskCounters[source.Disks.Count];

        // Assertions stay outside the measured loop: Assert.Equal on enums allocates.
        Assert.Equal(DeviceReadStatus.Ok, source.Read(counters));
        Assert.Equal(0, Allocations.Measure(() => source.Read(counters)));
    }

    internal static void Replace(FixtureTree tree, string file, string oldText, string newText)
    {
        var text = File.ReadAllText(tree.PathOf(file));
        Assert.Contains(oldText, text, StringComparison.Ordinal);
        tree.Write(file, text.Replace(oldText, newText, StringComparison.Ordinal));
    }

    internal static void RemoveLines(FixtureTree tree, string file, params string[] containing)
    {
        var lines = File.ReadAllLines(tree.PathOf(file));
        var kept = lines.Where(l => !containing.Any(c => l.Contains(c, StringComparison.Ordinal))).ToArray();
        Assert.True(kept.Length < lines.Length);
        tree.Write(file, string.Join('\n', kept) + "\n");
    }

    private static DiskCounters Counters(ulong readBytes, ulong writeBytes, ulong reads, ulong writes,
        ulong busyTicks) => new()
    {
        ReadBytes = readBytes,
        WriteBytes = writeBytes,
        ReadOperations = reads,
        WriteOperations = writes,
        BusyTicks = busyTicks,
    };
}
