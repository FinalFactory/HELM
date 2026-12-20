using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Helm.App.DesignData;
using Helm.App.Formatting;
using Helm.App.Graphs;
using Helm.App.ViewModels.Pages;
using Helm.Core.Sensors;

namespace Helm.App.Tests.Pages;

public sealed class PowerPageViewModelTests
{
    [Fact]
    public void A_battery_shows_charge_state_power_and_time_remaining()
    {
        using var session = PerformanceTestData.Session();
        using var page = new PowerPageViewModel(session, TestData.Inline);

        Assert.True(page.HasBattery);
        var battery = Assert.Single(page.Batteries);
        Assert.Equal("Battery", battery.Name);
        Assert.Equal(ValueFormatter.Default.Format(SyntheticSignals.BatteryLevel(0), SensorUnit.Percent).Number,
            battery.LevelValue);
        Assert.Equal("%", battery.LevelUnit);
        Assert.Equal(SyntheticSignals.BatteryLevel(0) / 100, battery.LevelFraction, 9);
        Assert.Equal("discharging", battery.StateText); // negative power: the battery delivers
        Assert.StartsWith("-", battery.PowerText, StringComparison.Ordinal);
        Assert.NotEqual(SensorFormatter.NotAvailable, battery.TimeText);
        Assert.Equal(["Remaining energy", "Full charge energy", "Voltage"], battery.Others.Select(o => o.Name));
        Assert.False(page.HasNoPowerSensors);
    }

    [Fact]
    public void Without_a_battery_the_page_explains_why()
    {
        using var session = PerformanceTestData.Session(battery: false);
        using var page = new PowerPageViewModel(session, TestData.Inline);

        Assert.False(page.HasBattery);
        Assert.Empty(page.Batteries);
        Assert.Equal("No battery or UPS detected", page.NoBatteryTitle);
        Assert.Contains("battery", page.NoBatteryText, StringComparison.Ordinal);
        Assert.True(page.HasSources); // the rest of the page still works
    }

    [Fact]
    public void The_total_adds_measured_cpu_and_gpu_power_and_says_it_is_partial()
    {
        using var session = PerformanceTestData.Session();
        using var page = new PowerPageViewModel(session, TestData.Inline);

        Assert.Equal(["CPU package", "NVIDIA GeForce RTX 4090"], page.Sources.Select(s => s.Label));
        var total = SyntheticSignals.CpuPackagePower(0) + SyntheticSignals.GpuPower(0);
        var expected = ValueFormatter.Default.Format(total, SensorUnit.Watt);
        Assert.Equal(expected.Number, page.TotalValue);
        Assert.Equal("W", page.TotalUnit);
        Assert.Equal("measured components only · CPU package + 1 GPU", page.TotalNote);
        Assert.Equal("MEASURED DRAW · PARTIAL", page.TotalLabel);
        Assert.Equal(SyntheticSignals.CpuPackagePower(0) / total, page.Sources[0].Fraction, 9);

        Assert.Equal("cpu/0/power", page.CpuPower?.GraphSensor?.Value);
        Assert.Equal("cpu/clock", page.CpuClock?.GraphSensor?.Value);
        Assert.Same(page.Context, page.CpuPower!.Context);
        var gpu = Assert.Single(page.GpuPower);
        Assert.Equal("NVIDIA GEFORCE RTX 4090 · POWER", gpu.Title);
    }

    [Fact]
    public void Missing_power_sensors_leave_a_dash_not_a_zero()
    {
        using var session = PerformanceTestData.Session(missing: new HashSet<SensorRole>
        {
            SensorRole.CpuPackagePower, SensorRole.GpuPower,
        }, battery: false);
        using var page = new PowerPageViewModel(session, TestData.Inline);

        Assert.False(page.HasSources);
        Assert.Equal(SensorFormatter.NotAvailable, page.TotalValue);
        Assert.Equal("", page.TotalNote);
        Assert.Null(page.CpuPower);
        Assert.True(page.HasCpuGraphs); // the clock is still there
        Assert.False(page.HasGpuPower);
        Assert.StartsWith("Nothing to add up", page.NoSourcesText, StringComparison.Ordinal);
        Assert.False(page.HasNoPowerSensors); // per-core power sensors are still there
    }

    [Fact]
    public void Other_power_and_energy_sensors_are_listed_and_switchable()
    {
        var time = new ManualTimeProvider(TestData.Start);
        using var fake = PerformanceTestData.Session(time);
        using var session = new RequestCountingSession(fake);
        using var page = new PowerPageViewModel(session, TestData.Inline);
        page.SetActive(true);

        Assert.Equal(16, page.OtherPower.Count);
        Assert.All(page.OtherPower, r => Assert.True(r.CanRequest));
        Assert.Equal(["Package energy", "Energy since driver load"], page.Energy.Select(e => e.Name));
        Assert.DoesNotContain(page.Energy, e => e.Id.StartsWith("battery/", StringComparison.Ordinal));

        var energy = page.Energy[1];
        Assert.Equal(SensorFormatter.NotAvailable, energy.Value);
        energy.IsRequested = true;
        PerformanceTestData.Advance(time, fake, 1);
        Assert.NotEqual(SensorFormatter.NotAvailable, energy.Value);
        Assert.Equal(1, session.ActiveCount);

        page.SetActive(false);
        Assert.Equal(0, session.ActiveCount);
        Assert.Equal(1, session.DisposeCount);
    }
}

/// <summary>The Power page in the real window, with screenshots for review.</summary>
public sealed class PowerPageViewTests
{
    [AvaloniaFact]
    public void Power_with_battery()
    {
        using var window = new PerformanceWindow("power");
        window.Advance(2);

        Assert.True(window.Find<ItemsControl>("BatteryList").IsVisible);
        Assert.False(window.Find<StackPanel>("NoBatteryPanel").IsVisible);
        Assert.Equal(2, window.Find<ItemsControl>("SourceList").ItemCount);
        Assert.Equal("cpu/0/power", window.Find<TimeGraph>("CpuPowerGraph").Sensor?.Value);
        Assert.Same(window.Find<TimeGraph>("CpuPowerGraph").CursorModel,
            window.Find<TimeGraph>("CpuClockGraph").CursorModel);
        Screenshots.Save(window.Window);

        var scroller = window.Find<ScrollViewer>("PowerScroller");
        scroller.Offset = new Avalonia.Vector(0, scroller.Extent.Height);
        PerformanceWindow.Pump();
        Screenshots.Save(window.Window, "Power_with_battery_scrolled");
    }

    [AvaloniaFact]
    public void Power_without_battery()
    {
        using var window = new PerformanceWindow("power", battery: false);
        window.Advance(1);

        Assert.False(window.Find<ItemsControl>("BatteryList").IsVisible);
        Assert.True(window.Find<StackPanel>("NoBatteryPanel").IsVisible);
        Screenshots.Save(window.Window);
    }

    [AvaloniaFact]
    public void Power_without_power_sensors()
    {
        using var window = new PerformanceWindow("power", battery: false, missing: new HashSet<SensorRole>
        {
            SensorRole.CpuPackagePower, SensorRole.GpuPower,
        });
        window.Advance(1);

        Assert.False(window.Find<TimeGraph>("CpuPowerGraph").IsEffectivelyVisible);
        Assert.True(window.Find<TimeGraph>("CpuClockGraph").IsEffectivelyVisible);
        Screenshots.Save(window.Window);
    }
}
