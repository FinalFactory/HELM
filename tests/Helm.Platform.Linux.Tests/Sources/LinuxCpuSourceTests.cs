using Helm.Core.Platform;
using Helm.Platform.Linux.Sources;

namespace Helm.Platform.Linux.Tests.Sources;

public sealed class LinuxCpuSourceTests
{
    [Theory]
    [InlineData("0-31", new[] { 0, 31 }, 32)]
    [InlineData("0", new[] { 0, 0 }, 1)]
    [InlineData("0-3,8-11", new[] { 0, 11 }, 8)]
    [InlineData("0,2-5\n", new[] { 0, 5 }, 5)]
    [InlineData(" 4-5 , 0-1 ", new[] { 0, 5 }, 4)]
    public void CpuList_parses_kernel_range_lists(string text, int[] firstAndLast, int count)
    {
        var cpus = CpuList.Parse(text);

        Assert.NotNull(cpus);
        Assert.Equal(count, cpus.Length);
        Assert.Equal(firstAndLast[0], cpus[0]);
        Assert.Equal(firstAndLast[1], cpus[^1]);
        Assert.Equal(cpus.Order(), cpus);
    }

    [Fact]
    public void CpuList_lists_every_number_of_a_split_range()
    {
        Assert.Equal([0, 1, 2, 3, 8, 9, 10, 11], CpuList.Parse("0-3,8-11")!);
        Assert.Equal([0, 2, 3, 4, 5], CpuList.Parse("0,2-5")!);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("\n")]
    [InlineData("3-1")]
    [InlineData("a-b")]
    [InlineData("0-99999")]
    [InlineData("-1")]
    public void CpuList_rejects_malformed_lists(string? text) => Assert.Null(CpuList.Parse(text));

    [Fact]
    public void Captured_wsl_machine_reports_info_and_exact_times()
    {
        using var source = LinuxCpuSource.TryCreate(FixtureTree.Captured("wsl"));

        Assert.NotNull(source);
        var info = source.Info;
        Assert.Equal("AMD Ryzen 9 9950X3D 16-Core Processor", info.ModelName);
        Assert.Equal("AuthenticAMD", info.Vendor);
        Assert.Equal(32, info.LogicalProcessorCount);
        Assert.Equal(16, info.PhysicalCoreCount);
        Assert.Null(info.PackageOfProcessor);
        Assert.Equal(Enumerable.Range(0, 32), source.CpuNumbers);
        Assert.Equal((CpuTimeFields)0xFF, source.SupportedFields);

        var times = new CpuTimes[32];
        Assert.True(source.TryReadTimes(times));
        // cpu0 1322 0 1099 2751355 1275 0 1706 0 0 0
        Assert.Equal(Times(1322, 0, 1099, 2751355, 1275, 0, 1706, 0), times[0]);
        // cpu31 1020 0 535 2753701 445 0 4 0 0 0
        Assert.Equal(Times(1020, 0, 535, 2753701, 445, 0, 4, 0), times[31]);
        Assert.All(times, t => Assert.True(t.Total > 0));
    }

    [Fact]
    public void Offline_processor_keeps_its_slot_and_is_written_as_zeros()
    {
        using var source = LinuxCpuSource.TryCreate(FixtureTree.Captured("server"));

        Assert.NotNull(source);
        // possible = 0-3,8-11; cpu3 is offline (no /proc/stat line, no topology).
        Assert.Equal([0, 1, 2, 3, 8, 9, 10, 11], source.CpuNumbers);
        Assert.Equal(8, source.Info.LogicalProcessorCount);

        var times = new CpuTimes[8];
        times[3].User = 999; // Must be cleared, not left over.
        Assert.True(source.TryReadTimes(times));
        Assert.Equal(default, times[3]);
        Assert.Equal(Times(1000, 10, 500, 10000, 20, 5, 10, 0), times[0]);
        Assert.Equal(Times(300, 1, 150, 1000, 3, 1, 1, 3), times[2]);
        Assert.Equal(Times(400, 5, 200, 9000, 40, 4, 9, 1), times[4]); // cpu8
        // cpu11 has guest 50 and guest_nice 25: already part of user and nice, so ignored.
        Assert.Equal(Times(100, 30, 50, 380, 10, 3, 5, 0), times[7]);
    }

    [Fact]
    public void Two_socket_machine_maps_packages_and_counts_physical_cores()
    {
        using var source = LinuxCpuSource.TryCreate(FixtureTree.Captured("server"));

        Assert.NotNull(source);
        var info = source.Info;
        Assert.Equal("Intel(R) Xeon(R) Gold 6338 CPU @ 2.00GHz", info.ModelName);
        Assert.Equal("GenuineIntel", info.Vendor);
        // Distinct (package, core) pairs: (0,0) (0,1) (1,0) (1,1); offline cpu3 has no topology.
        Assert.Equal(4, info.PhysicalCoreCount);
        Assert.Equal([0, 0, 0, 0, 1, 1, 1, 1], info.PackageOfProcessor);
        Assert.Equal(2, info.PackageCount);
    }

    [Fact]
    public void Hotplug_slots_in_possible_that_hold_no_processor_are_not_listed()
    {
        // Firmware lists 64 entries for a 32-thread CPU ("smpboot: Allowing 64 CPUs, 32 hotplug CPUs").
        using var tree = FixtureTree.Empty()
            .Write("sys/devices/system/cpu/possible", "0-63\n")
            .Write("sys/devices/system/cpu/present", "0-31\n");
        var stat = new System.Text.StringBuilder("cpu  32 0 32 32 0 0 0 0\n");
        for (var cpu = 0; cpu < 32; cpu++)
        {
            stat.Append(System.Globalization.CultureInfo.InvariantCulture, $"cpu{cpu} 1 0 1 1 0 0 0 0\n");
            tree.Write($"sys/devices/system/cpu/cpu{cpu}/topology/physical_package_id", "0\n")
                .Write($"sys/devices/system/cpu/cpu{cpu}/topology/core_id", $"{cpu / 2}\n");
        }

        tree.Write("proc/stat", stat.ToString());
        using var source = LinuxCpuSource.TryCreate(tree.Options);

        Assert.NotNull(source);
        Assert.Equal(32, source.Info.LogicalProcessorCount);
        Assert.Equal(16, source.Info.PhysicalCoreCount);
        Assert.Equal(Enumerable.Range(0, 32), source.CpuNumbers);
    }

    [Fact]
    public void Sparse_package_ids_are_renumbered_densely()
    {
        using var tree = FixtureTree.Empty()
            .Write("proc/stat", "cpu  2 0 2 2 0 0 0 0\ncpu0 1 0 1 1 0 0 0 0\ncpu1 1 0 1 1 0 0 0 0\n")
            .Write("sys/devices/system/cpu/possible", "0-1\n")
            .Write("sys/devices/system/cpu/cpu0/topology/physical_package_id", "2\n")
            .Write("sys/devices/system/cpu/cpu0/topology/core_id", "0\n")
            .Write("sys/devices/system/cpu/cpu1/topology/physical_package_id", "5\n")
            .Write("sys/devices/system/cpu/cpu1/topology/core_id", "0\n");

        using var source = LinuxCpuSource.TryCreate(tree.Options);

        Assert.NotNull(source);
        Assert.Equal([0, 1], source.Info.PackageOfProcessor);
        Assert.Equal(2, source.Info.PhysicalCoreCount);
    }

    [Fact]
    public void Arm_board_uses_model_and_implementer()
    {
        using var tree = FixtureTree.Empty()
            .Write("proc/stat", "cpu  4 0 4 4 0 0 0 0 0 0\ncpu0 1 0 1 1 0 0 0 0 0 0\ncpu1 1 0 1 1 0 0 0 0 0 0\n")
            .Write("sys/devices/system/cpu/possible", "0-1\n")
            .Write("proc/cpuinfo", """
                processor	: 0
                BogoMIPS	: 108.00
                Features	: fp asimd evtstrm crc32 cpuid
                CPU implementer	: 0x41
                CPU architecture: 8
                CPU part	: 0xd08

                processor	: 1
                CPU implementer	: 0x41

                Hardware	: BCM2835
                Revision	: d03114
                Model		: Raspberry Pi 4 Model B Rev 1.4
                """);

        using var source = LinuxCpuSource.TryCreate(tree.Options);

        Assert.NotNull(source);
        Assert.Equal("Raspberry Pi 4 Model B Rev 1.4", source.Info.ModelName);
        Assert.Equal("ARM", source.Info.Vendor);
        Assert.Equal(0, source.Info.PhysicalCoreCount); // No topology: unknown, not guessed.
    }

    [Fact]
    public void Missing_cpuinfo_falls_back_to_generic_name_and_empty_vendor()
    {
        using var tree = FixtureTree.Empty()
            .Write("proc/stat", "cpu  1 0 1 1 0 0 0 0\ncpu0 1 0 1 1 0 0 0 0\n")
            .Write("sys/devices/system/cpu/possible", "0\n");

        using var source = LinuxCpuSource.TryCreate(tree.Options);

        Assert.NotNull(source);
        Assert.Equal("CPU", source.Info.ModelName);
        Assert.Equal("", source.Info.Vendor);
    }

    [Fact]
    public void Without_sysfs_the_processors_in_proc_stat_are_used()
    {
        using var tree = FixtureTree.Empty()
            .Write("proc/stat", "cpu  3 0 3 3 0 0 0 0\ncpu0 1 0 1 1 0 0 0 0\ncpu1 1 0 1 1 0 0 0 0\n" +
                "cpu2 1 0 1 1 0 0 0 0\nintr 0\n");

        using var source = LinuxCpuSource.TryCreate(tree.Options);

        Assert.NotNull(source);
        Assert.Equal(3, source.Info.LogicalProcessorCount);
    }

    [Fact]
    public void Processors_beyond_the_possible_list_are_ignored()
    {
        using var tree = FixtureTree.Empty()
            .Write("proc/stat", "cpu  2 0 2 2 0 0 0 0\ncpu0 1 0 1 1 0 0 0 0\ncpu7 5 0 5 5 0 0 0 0\n")
            .Write("sys/devices/system/cpu/possible", "0-1\n");

        using var source = LinuxCpuSource.TryCreate(tree.Options);
        Assert.NotNull(source);
        var times = new CpuTimes[2];

        Assert.True(source.TryReadTimes(times));
        Assert.Equal(1UL, times[0].User);
        Assert.Equal(default, times[1]);
    }

    [Fact]
    public void Missing_proc_stat_yields_no_source()
    {
        using var tree = FixtureTree.Empty();
        Assert.Null(LinuxCpuSource.TryCreate(tree.Options));
    }

    [Fact]
    public void Proc_stat_without_processor_lines_reads_as_failure()
    {
        using var tree = FixtureTree.CopyOf("server");
        using var source = LinuxCpuSource.TryCreate(tree.Options);
        Assert.NotNull(source);
        tree.Write("proc/stat", "intr 0\nctxt 1\n");

        Assert.False(source.TryReadTimes(new CpuTimes[8]));
    }

    [Fact]
    public void Times_follow_file_changes()
    {
        using var tree = FixtureTree.CopyOf("server");
        using var source = LinuxCpuSource.TryCreate(tree.Options);
        Assert.NotNull(source);
        var times = new CpuTimes[8];
        tree.Write("proc/stat", "cpu  0 0 0 0 0 0 0 0\ncpu0 2000 10 500 10000 20 5 10 0 0 0\n");

        Assert.True(source.TryReadTimes(times));
        Assert.Equal(2000UL, times[0].User);
        Assert.All(times.Skip(1), t => Assert.Equal(default, t));
    }

    [Fact]
    public void Warm_reads_do_not_allocate()
    {
        using var source = LinuxCpuSource.TryCreate(FixtureTree.Captured("wsl"));
        Assert.NotNull(source);
        var times = new CpuTimes[source.Info.LogicalProcessorCount];

        var allocated = Allocations.Measure(() => Assert.True(source.TryReadTimes(times)));

        Assert.Equal(0, allocated);
    }

    internal static CpuTimes Times(ulong user, ulong nice, ulong system, ulong idle, ulong ioWait, ulong irq,
        ulong softIrq, ulong steal) => new()
    {
        User = user,
        Nice = nice,
        System = system,
        Idle = idle,
        IoWait = ioWait,
        Irq = irq,
        SoftIrq = softIrq,
        Steal = steal,
    };
}
