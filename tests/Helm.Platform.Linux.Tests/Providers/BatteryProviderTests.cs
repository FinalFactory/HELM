using Helm.Core.Sensors;
using Helm.Platform.Linux.Providers;

namespace Helm.Platform.Linux.Tests.Providers;

public sealed class BatteryProviderTests
{
    private static ProviderRun Laptop() => new(new BatteryProvider(Fixtures.Options("laptop")));

    [Fact]
    public void Energy_based_battery_reports_level_power_energy_and_time_remaining()
    {
        using var run = Laptop();
        run.Sample();
        const string bat = "battery/bat0";

        Assert.Equal(76.0, run.Value($"{bat}/level"), 9);
        Assert.Equal(-9.876, run.Value($"{bat}/power"), 9);
        Assert.Equal(38.96 * 3600, run.Value($"{bat}/energy"), 6);
        Assert.Equal(51.25 * 3600, run.Value($"{bat}/energy/full"), 6);
        Assert.Equal(57.02 * 3600, run.Value($"{bat}/energy/design"), 6);
        Assert.Equal(38.96 * 3600 / 9.876, run.Value($"{bat}/time-remaining"), 6);
        Assert.Equal(11.87, run.Value($"{bat}/voltage"), 9);

        Assert.Equal(SensorRole.BatteryLevel, run.Sensor($"{bat}/level").Role);
        Assert.Equal(SensorKind.Level, run.Sensor($"{bat}/level").Kind);
        Assert.Equal(SensorRole.BatteryPower, run.Sensor($"{bat}/power").Role);
        Assert.Equal(SensorRole.BatteryTimeRemaining, run.Sensor($"{bat}/time-remaining").Role);
        Assert.Equal(SensorKind.Duration, run.Sensor($"{bat}/time-remaining").Kind);
        Assert.Equal(SensorKind.Energy, run.Sensor($"{bat}/energy").Kind);

        var component = run.Component(bat);
        Assert.Equal(ComponentKind.Battery, component.Kind);
        Assert.Equal("5B10W13975", component.Name);
        Assert.Equal("SMP", component.Properties[ComponentProperties.Vendor]);
        Assert.Equal("5B10W13975", component.Properties[ComponentProperties.Model]);
        Assert.Equal("BAT0", component.Properties[ComponentProperties.Key]);
        Assert.Equal(ComponentIds.System, component.Parent);
    }

    [Fact]
    public void Charge_based_battery_converts_with_the_design_voltage()
    {
        using var run = Laptop();
        run.Sample();
        const string bat = "battery/bat1";

        // No capacity attribute: the level is charge_now / charge_full.
        Assert.Equal(75.0, run.Value($"{bat}/level"), 9);
        // 1.5 A at 12 V while charging.
        Assert.Equal(18.0, run.Value($"{bat}/power"), 9);
        // 3 Ah at 11.1 V = 33.3 Wh.
        Assert.Equal(33.3 * 3600, run.Value($"{bat}/energy"), 6);
        Assert.Equal(4.0 * 11.1 * 3600, run.Value($"{bat}/energy/full"), 6);
        Assert.Equal(4.4 * 11.1 * 3600, run.Value($"{bat}/energy/design"), 6);
        // Charging: no honest "remaining" time from these values.
        Assert.True(double.IsNaN(run.Value($"{bat}/time-remaining")));
        Assert.Equal("BAT1", run.Component(bat).Name);
    }

    [Fact]
    public void Peripheral_batteries_get_no_roles_and_mains_is_ignored()
    {
        using var run = Laptop();
        run.Sample();

        Assert.Equal(55.0, run.Value("battery/hidpp_battery_0/level"), 9);
        Assert.Equal(SensorRole.None, run.Sensor("battery/hidpp_battery_0/level").Role);
        Assert.False(run.Catalog.TryGetSensor(new SensorId("battery/hidpp_battery_0/power"), out _));
        Assert.False(run.Catalog.TryGetComponent(new ComponentId("battery/ac"), out _));
        Assert.Equal(2, run.Catalog.FindAll(SensorRole.BatteryLevel).Count);
    }

    [Fact]
    public void Battery_is_sampled_at_most_every_five_seconds()
    {
        using var tree = new TempTree("laptop");
        using var run = new ProviderRun(new BatteryProvider(tree.Options));
        run.Sample();
        tree.Write("sys/class/power_supply/BAT0/capacity", "75\n");

        run.Time!.Advance(TimeSpan.FromSeconds(1));
        run.Sample();
        Assert.Equal(76.0, run.Value("battery/bat0/level"), 9);

        run.Time.Advance(TimeSpan.FromSeconds(4));
        run.Sample();
        Assert.Equal(75.0, run.Value("battery/bat0/level"), 9);
    }

    [Theory]
    [InlineData("Discharging\n", "Discharging")]
    [InlineData("Charging\n", "Charging")]
    [InlineData("Full\n", "Full")]
    [InlineData("Not charging\n", "NotCharging")]
    [InlineData("Unknown\n", "Unknown")]
    [InlineData("", "Unknown")]
    public void Status_is_parsed(string text, string status) =>
        Assert.Equal(Enum.Parse<BatteryStatus>(status),
            BatteryProvider.ParseStatus(System.Text.Encoding.ASCII.GetBytes(text)));

    [Theory]
    [InlineData(9.5, "Discharging", -9.5)]
    [InlineData(-9.5, "Discharging", -9.5)]
    [InlineData(-9.5, "Charging", 9.5)]
    [InlineData(0.0, "Full", 0.0)]
    [InlineData(-3.0, "Unknown", -3.0)]
    [InlineData(3.0, "Unknown", double.NaN)]
    public void Power_sign_follows_the_status(double reported, string status, double expected) =>
        Assert.Equal(expected, BatteryProvider.SignedPower(reported, Enum.Parse<BatteryStatus>(status)));

    [Fact]
    public void A_peripheral_battery_that_connects_later_is_found()
    {
        // A desktop without a battery; then a Bluetooth mouse connects.
        using var tree = new TempTree("desktop");
        using var run = new ProviderRun(new BatteryProvider(tree.Options));
        run.Sample();
        Assert.Empty(run.Catalog.Sensors);

        const string mouse = "sys/class/power_supply/hidpp_battery_1";
        tree.Write($"{mouse}/type", "Battery\n");
        tree.Write($"{mouse}/scope", "Device\n");
        tree.Write($"{mouse}/capacity", "80\n");
        tree.Write($"{mouse}/model_name", "MX Master 3\n");
        run.Sample(TimeSpan.FromSeconds(5));

        Assert.Equal(80.0, run.Value("battery/hidpp_battery_1/level"), 9);
        Assert.Equal(SensorRole.None, run.Sensor("battery/hidpp_battery_1/level").Role);
        Assert.Equal("MX Master 3", run.Component("battery/hidpp_battery_1").Name);

        Directory.Delete(tree.Root + "/" + mouse, recursive: true);
        run.Sample(TimeSpan.FromSeconds(5));
        Assert.Empty(run.Catalog.Sensors);
    }

    [Fact]
    public void Names_that_sanitize_to_the_same_id_get_distinct_ids()
    {
        using var tree = new TempTree();
        tree.Write("sys/class/power_supply/BAT 0/type", "Battery\n");
        tree.Write("sys/class/power_supply/BAT 0/capacity", "10\n");
        tree.Write("sys/class/power_supply/BAT_0/type", "Battery\n");
        tree.Write("sys/class/power_supply/BAT_0/capacity", "20\n");
        using var run = new ProviderRun(new BatteryProvider(tree.Options));
        run.Sample();

        Assert.Equal(10.0, run.Value("battery/bat_0/level"), 9);
        Assert.Equal(20.0, run.Value("battery/bat_0-2/level"), 9);
    }

    [Fact]
    public void Attributes_that_exist_but_fail_are_explained()
    {
        using var tree = new TempTree("laptop");
        tree.Write("sys/class/power_supply/BAT0/cycle_count", "1\n");
        tree.Write("sys/class/power_supply/BAT0/energy_full_design", "");
        using var run = new ProviderRun(new BatteryProvider(tree.Options));
        run.Sample();

        Assert.False(run.Catalog.TryGetSensor(new SensorId("battery/bat0/energy/design"), out _));
        var diagnostic = Assert.Single(run.Diagnostics("linux.power_supply"));
        Assert.Contains("BAT0", diagnostic, StringComparison.Ordinal);
        Assert.Contains("energy_full_design", diagnostic, StringComparison.Ordinal);
    }
}
