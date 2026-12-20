using System.Text;
using Helm.Core.Sensors;
using Helm.Platform.MacOS.Interop;
using Helm.Platform.MacOS.Power;
using Helm.Platform.MacOS.Storage;

namespace Helm.Platform.MacOS.Tests;

public sealed class ConversionTests
{
    private const ulong PageSize = 16_384;
    private const ulong Total = 16UL * 1024 * 1024 * 1024;

    [Fact]
    public void Memory_follows_activity_monitor()
    {
        var vm = new VmStatistics64
        {
            InternalPageCount = 300_000,
            PurgeableCount = 20_000,
            WireCount = 100_000,
            CompressorPageCount = 50_000,
            ExternalPageCount = 200_000,
            FreeCount = 123, // free and speculative do not enter any of the figures
            SpeculativeCount = 456,
        };

        var reading = MacMemoryMath.ToReading(vm, PageSize, Total);

        var used = (280_000UL + 100_000 + 50_000) * PageSize; // app (internal - purgeable) + wired + compressed
        Assert.Equal(Total, reading.Total);
        Assert.Equal(used, reading.Used);
        Assert.Equal(Total - used, reading.Available);
        Assert.Equal(220_000UL * PageSize, reading.Cached); // external + purgeable
        Assert.Equal(0UL, reading.CommitTotal);
    }

    [Fact]
    public void Memory_never_reports_used_above_total_or_negative_app_memory()
    {
        var vm = new VmStatistics64 { InternalPageCount = 10, PurgeableCount = 50, WireCount = 2_000_000 };

        var reading = MacMemoryMath.ToReading(vm, PageSize, Total);

        Assert.Equal(Total, reading.Used);
        Assert.Equal(0UL, reading.Available);
    }

    [Theory]
    [InlineData(80, 100, 80.0)] // Apple Silicon: percent
    [InlineData(2500, 5000, 50.0)] // Intel: mAh
    [InlineData(5100, 5000, 100.0)]
    public void Battery_level_is_the_capacity_ratio(long current, long max, double expected) =>
        Assert.Equal(expected, BatteryMath.LevelPercent(current, max), 6);

    [Fact]
    public void Battery_level_without_capacity_is_unavailable() =>
        Assert.True(double.IsNaN(BatteryMath.LevelPercent(50, 0)));

    [Theory]
    [InlineData(-1500L, -1500L)]
    [InlineData(1200L, 1200L)]
    [InlineData(4294965796L, -1500L)] // 32-bit two's complement stored in a 64-bit CFNumber
    [InlineData(0L, 0L)]
    public void Battery_current_sign_is_recovered(long raw, long expected) =>
        Assert.Equal(expected, BatteryMath.ToSigned(raw));

    [Fact]
    public void Battery_power_is_negative_while_discharging()
    {
        Assert.Equal(-18.0, BatteryMath.PowerWatts(12_000, -1_500), 9);
        Assert.Equal(24.0, BatteryMath.PowerWatts(12_000, 2_000), 9);
    }

    [Fact]
    public void Battery_energy_converts_mah_at_voltage_to_joules()
    {
        // 5000 mAh at 12 V = 60 Wh = 216 kJ.
        Assert.Equal(216_000.0, BatteryMath.EnergyJoules(5_000, 12_000), 6);
        Assert.True(double.IsNaN(BatteryMath.EnergyJoules(5_000, 0)));
    }

    [Theory]
    [InlineData(90L, true, 5400.0)]
    [InlineData(90L, false, double.NaN)] // charging: the driver reports time to full
    [InlineData(65535L, true, double.NaN)] // still calculating
    [InlineData(0L, true, 0.0)]
    public void Battery_time_is_only_time_to_empty(long minutes, bool discharging, double expected) =>
        Assert.Equal(expected, BatteryMath.TimeToEmptySeconds(minutes, discharging));

    [Theory]
    [InlineData("disk0", true)]
    [InlineData("disk12", true)]
    [InlineData("disk0s1", false)]
    [InlineData("disk", false)]
    [InlineData("rdisk0", false)]
    public void Disk_whole_names(string name, bool expected) =>
        Assert.Equal(expected, DiskClassification.IsWholeDiskName(Encoding.ASCII.GetBytes(name)));

    [Theory]
    [InlineData(null, false, true)]
    [InlineData("Internal", false, true)]
    [InlineData("External", false, true)]
    [InlineData("File", false, false)] // mounted disk image
    [InlineData("RAM", false, false)] // RAM disk
    [InlineData("Internal", true, false)] // APFS synthesized container
    public void Disk_total_heuristic(string? location, bool synthesized, bool expected) =>
        Assert.Equal(expected, DiskClassification.CountsTowardTotal(location, synthesized));

    [Fact]
    public void Boot_time_converts_timeval()
    {
        var boot = HostInfoMath.ToBootTime(new Timeval { Seconds = 1_700_000_000, Microseconds = 250_000 });
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1_700_000_000).AddMilliseconds(250), boot);
        Assert.Null(HostInfoMath.ToBootTime(default));
        Assert.Null(HostInfoMath.ToBootTime(new Timeval { Seconds = 1, Microseconds = 1_000_000 }));
    }

    [Fact]
    public void Decoding_handles_sysctl_integer_widths_and_c_strings()
    {
        Assert.True(DarwinDecoding.TryDecodeUnsigned([0x00, 0x40, 0x00, 0x00], out var pageSize));
        Assert.Equal(16_384UL, pageSize);
        Assert.True(DarwinDecoding.TryDecodeUnsigned(BitConverter.GetBytes(68_719_476_736UL), out var memory));
        Assert.Equal(68_719_476_736UL, memory);
        Assert.False(DarwinDecoding.TryDecodeUnsigned([1, 2, 3], out _));

        Assert.Equal("Apple M2 Pro", DarwinDecoding.DecodeCString("Apple M2 Pro\0garbage"u8));
        Assert.Equal("APPLE SSD AP0512Z", DarwinDecoding.DecodeCString("APPLE SSD AP0512Z   "u8));
    }

    [Fact]
    public void Cpu_ticks_map_mach_order_and_extend_32_bit_wrap()
    {
        var extenders = new WrappingCounter[4];
        // CPU_STATE_USER, CPU_STATE_SYSTEM, CPU_STATE_IDLE, CPU_STATE_NICE (osfmk/mach/machine.h).
        var first = MachCpuTicks.ToCpuTimes([uint.MaxValue - 9, 20, 30, 40], extenders);
        Assert.Equal(uint.MaxValue - 9UL, first.User);
        Assert.Equal(20UL, first.System);
        Assert.Equal(30UL, first.Idle);
        Assert.Equal(40UL, first.Nice);

        var wrapped = MachCpuTicks.ToCpuTimes([5, 21, 31, 41], extenders);
        Assert.Equal(uint.MaxValue - 9UL + 15, wrapped.User);
        Assert.Equal(21UL, wrapped.System);
    }
}
