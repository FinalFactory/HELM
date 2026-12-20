using Helm.Platform.Windows.Providers;
using static Helm.Platform.Windows.Interop.NativeMethods;

namespace Helm.Platform.Windows.Tests.Providers;

public class BatteryMathTests
{
    [Fact]
    public void Discharging_battery_converts_to_canonical_units()
    {
        var state = new SystemBatteryState
        {
            BatteryPresent = 1,
            Discharging = 1,
            MaxCapacity = 50_000, // mWh
            RemainingCapacity = 20_000,
            Rate = -12_500, // mW, negative while discharging
            EstimatedTime = 5_760, // s
        };

        var reading = BatteryMath.Convert(state);

        Assert.Equal(40, reading.LevelPercent, 9);
        Assert.Equal(-12.5, reading.PowerWatts, 9);
        Assert.Equal(72_000, reading.RemainingJoules, 9);
        Assert.Equal(180_000, reading.FullJoules, 9);
        Assert.Equal(5_760, reading.TimeRemainingSeconds, 9);
    }

    [Fact]
    public void Charging_battery_has_positive_power_and_no_runtime_estimate()
    {
        var state = new SystemBatteryState
        {
            AcOnLine = 1,
            BatteryPresent = 1,
            Charging = 1,
            MaxCapacity = 60_000,
            RemainingCapacity = 30_000,
            Rate = 45_000,
            EstimatedTime = 3_600,
        };

        var reading = BatteryMath.Convert(state);

        Assert.Equal(50, reading.LevelPercent, 9);
        Assert.Equal(45, reading.PowerWatts, 9);
        Assert.True(double.IsNaN(reading.TimeRemainingSeconds));
    }

    [Fact]
    public void Unknown_values_stay_unavailable()
    {
        var state = new SystemBatteryState
        {
            BatteryPresent = 1,
            Discharging = 1,
            MaxCapacity = BatteryMath.Unknown,
            RemainingCapacity = BatteryMath.Unknown,
            Rate = BatteryMath.UnknownRate,
            EstimatedTime = BatteryMath.Unknown,
        };

        var reading = BatteryMath.Convert(state);

        Assert.True(double.IsNaN(reading.LevelPercent));
        Assert.True(double.IsNaN(reading.PowerWatts));
        Assert.True(double.IsNaN(reading.RemainingJoules));
        Assert.True(double.IsNaN(reading.FullJoules));
        Assert.True(double.IsNaN(reading.TimeRemainingSeconds));
    }

    [Fact]
    public void Zero_full_capacity_gives_no_level()
    {
        var reading = BatteryMath.Convert(new SystemBatteryState { BatteryPresent = 1, RemainingCapacity = 10 });

        Assert.True(double.IsNaN(reading.LevelPercent));
        Assert.Equal(0, reading.PowerWatts);
    }

    [Fact]
    public void Remaining_above_full_is_clamped_to_100_percent()
    {
        var reading = BatteryMath.Convert(new SystemBatteryState
        {
            BatteryPresent = 1,
            MaxCapacity = 40_000,
            RemainingCapacity = 40_400,
        });

        Assert.Equal(100, reading.LevelPercent);
    }

    [Fact]
    public void Relative_capacity_gives_a_level_but_no_energy_or_power()
    {
        // A USB HID UPS through hidbatt: BATTERY_CAPACITY_RELATIVE, capacities are percent-like units, not mWh.
        var state = new SystemBatteryState
        {
            BatteryPresent = 1,
            Discharging = 1,
            MaxCapacity = 100,
            RemainingCapacity = 90,
            Rate = -7,
            EstimatedTime = 1_200,
        };

        var reading = BatteryMath.Convert(state, relativeCapacity: true);

        Assert.Equal(90, reading.LevelPercent, 9);
        Assert.True(double.IsNaN(reading.RemainingJoules));
        Assert.True(double.IsNaN(reading.FullJoules));
        Assert.True(double.IsNaN(reading.PowerWatts));
        Assert.Equal(1_200, reading.TimeRemainingSeconds, 9);
    }

    [Fact]
    public unsafe void Battery_structs_match_the_native_sizes()
    {
        Assert.Equal(32, sizeof(SystemBatteryState));
        Assert.Equal(12, sizeof(BatteryQueryInformation));
        Assert.Equal(36, sizeof(BatteryInformation));
    }

    [Fact]
    public void Device_interface_lists_are_split_at_nulls()
    {
        var paths = new List<string>();
        MultiString.Split("a#1\0b#2\0\0", paths);
        Assert.Equal(["a#1", "b#2"], paths);

        paths.Clear();
        MultiString.Split("\0", paths);
        Assert.Empty(paths);
    }
}
