using Helm.App.Formatting;
using Helm.App.Graphs;
using Helm.App.Tests.Shell;
using Helm.App.ViewModels;
using Helm.App.ViewModels.Pages;
using Helm.Core.Platform;
using Helm.Core.Sensors;
using Helm.Core.SystemInfo;
using Helm.Runtime;

namespace Helm.App.Tests.Pages;

/// <summary>Regression tests for the page findings of the UX and performance reviews (artifacts/fix-c.json, "app").</summary>
public sealed class ReviewPageFixesTests
{
    private static readonly ModuleInfo WindowsBattery = new("windows.battery", "Battery and UPS",
        "Charge, power and time remaining of batteries and UPS units.");

    private static readonly ModuleInfo WindowsEmi = new("windows.emi", "CPU power (Energy Meter Interface)",
        "CPU package and core power.");

    [Fact]
    public void The_overview_asks_for_processes_every_few_seconds_instead_of_at_the_fast_interval()
    {
        using var session = new RecordingSession { ProcessesFollowVisibility = true };
        using var overview = new OverviewViewModel(session, TestData.Inline);

        overview.SetActive(true);
        Assert.True(session.ProcessesVisible);

        session.Advance(2); // the list arrives: back to the background cadence
        Assert.False(session.ProcessesVisible);
        var listTime = session.Processes.Time;
        Assert.NotEqual(DateTimeOffset.MinValue, listTime);

        session.Advance(3);
        Assert.False(session.ProcessesVisible);
        Assert.Equal(listTime, session.Processes.Time); // nothing new was asked for

        session.Advance(2); // 5 s after the last list: ask again
        Assert.True(session.ProcessesVisible);

        overview.SetActive(false);
        Assert.False(session.ProcessesVisible);
    }

    [Fact]
    public void A_first_list_without_cpu_shares_does_not_end_the_request()
    {
        using var session = new RecordingSession { ProcessesFollowVisibility = true, ProcessesWithoutRates = true };
        using var overview = new OverviewViewModel(session, TestData.Inline);
        overview.SetActive(true);

        session.Advance(2); // a list arrives, but without rates (the session's first read)
        Assert.True(session.ProcessesVisible);

        session.ProcessesWithoutRates = false;
        session.Advance(2);
        Assert.False(session.ProcessesVisible);
    }

    [Fact]
    public void Without_per_process_history_the_overview_keeps_processes_visible()
    {
        var settings = new Runtime.Settings.HelmSettings();
        settings.Collection.PerProcessHistory = false; // switching off would stop the reads and lose the CPU rates
        using var session = new RecordingSession(settings: settings) { ProcessesFollowVisibility = true };
        using var overview = new OverviewViewModel(session, TestData.Inline);

        overview.SetActive(true);
        session.Advance(10);

        Assert.True(session.ProcessesVisible);
        Assert.Equal([true], session.VisibilityChanges);
    }

    [Fact]
    public void A_switched_off_battery_module_is_said_so_instead_of_claiming_there_is_no_battery()
    {
        using var session = new RecordingSession(battery: false,
            modules: [new ModuleState(WindowsBattery, false, false, false, [])]);
        using var page = new PowerPageViewModel(session, TestData.Inline);
        page.SetActive(true);

        Assert.False(page.HasBattery);
        Assert.DoesNotContain("reports none", page.NoBatteryText, StringComparison.Ordinal);
        Assert.Contains("Battery and UPS", page.NoBatteryText, StringComparison.Ordinal);
        Assert.Contains("switched off", page.NoBatteryText, StringComparison.Ordinal);
        Assert.Equal("Battery module switched off", page.NoBatteryTitle);

        // Switched back on (and still nothing): now the machine really reports none.
        session.ApplyModules(new Dictionary<string, bool> { ["windows.battery"] = true });
        Assert.Equal("No battery or UPS detected", page.NoBatteryTitle);
        Assert.Contains("reports none", page.NoBatteryText, StringComparison.Ordinal);
    }

    [Fact]
    public void Switched_off_power_modules_are_named_where_the_page_has_no_power_sensors()
    {
        using var session = new RecordingSession(modules: [new ModuleState(WindowsEmi, false, false, false, [])]);
        session.ApplyModules(new Dictionary<string, bool> { ["nvml"] = false });
        using var page = new PowerPageViewModel(session, TestData.Inline);
        page.SetActive(true);

        Assert.StartsWith("Switched off in Settings → Modules: NVIDIA GPUs (NVML), CPU power (Energy Meter Interface).",
            page.NoPowerText, StringComparison.Ordinal);
        Assert.StartsWith("Switched off in Settings → Modules: NVIDIA GPUs (NVML), CPU power (Energy Meter Interface).",
            page.NoSourcesText, StringComparison.Ordinal);
        Assert.DoesNotContain("on this machine", page.NoPowerText, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0.0, double.NaN, 0.0)]     // idle disk with the scale fixed at 0: on the baseline
    [InlineData(5.0, double.NaN, 1.0)]     // flat above a fixed minimum: the range spans minimum to value
    [InlineData(100.0, 100.0, 1.0)]        // flat at a fixed maximum: at the top
    public void A_flat_series_with_a_fixed_bound_is_drawn_against_that_bound(double value, double maximum,
        double expectedPosition)
    {
        var values = new[] { value, value, value, value };
        var (low, high) = Sparkline.ScaleRange(values, values.Length, minimum: 0, maximum);

        Assert.True(high > low);
        var position = (value - low) / (high - low);
        Assert.Equal(expectedPosition, position, 9);
    }

    [Fact]
    public void A_flat_series_without_fixed_bounds_stays_in_the_middle()
    {
        var values = new[] { 42.0, 42.0, double.NaN, 42.0 };
        var (low, high) = Sparkline.ScaleRange(values, values.Length, double.NaN, double.NaN);

        Assert.Equal(0.5, (42 - low) / (high - low), 9);
    }

    [Theory]
    [InlineData(0.85)]
    [InlineData(12)]
    [InlineData(180)]
    [InlineData(4800)]
    [InlineData(200_000)]
    public void Incident_durations_read_like_the_incident_sentences(double seconds)
    {
        var span = TimeSpan.FromSeconds(seconds);
        Assert.Equal(SensorFormatter.FormatDuration(span), ValueFormatter.FormatSpan(span));
    }

    [Fact]
    public void Trigger_start_services_and_pausing_ones_are_named_and_ranked()
    {
        var trigger = new ServiceRowViewModel(new ServiceInfo("WbioSrvc", "Windows Biometric Service", null,
            ServiceState.Pausing, ServiceStartMode.TriggerStart, 1200, "LocalSystem", null));

        Assert.Equal("manual (trigger)", trigger.StartModeText);
        Assert.Equal("pausing", trigger.StateText);
        Assert.True(trigger.IsTransient);
        Assert.False(trigger.IsStopped);
    }

    [Fact]
    public void Sorting_by_startup_puts_trigger_start_next_to_manual()
    {
        static ServiceInfo Service(string name, ServiceStartMode mode) =>
            new(name, name, null, ServiceState.Stopped, mode, null, null, null);
        var rows = new[]
        {
            Service("d", ServiceStartMode.Disabled), Service("t", ServiceStartMode.TriggerStart),
            Service("m", ServiceStartMode.Manual), Service("a", ServiceStartMode.Automatic),
        }.Select(static s => new ServiceRowViewModel(s)).ToList();

        rows.Sort(static (x, y) => x.StartModeRank.CompareTo(y.StartModeRank));

        Assert.Equal(["a", "m", "t", "d"], rows.Select(static r => r.Name));
    }

    [Fact]
    public void A_service_manager_that_cannot_be_queried_says_why()
    {
        using var session = new RecordingSession { ServicesFailure = "Access is denied." };
        using var page = new ServicesPageViewModel(session, TestData.Inline, TestData.Inline);
        page.SetActive(true);

        Assert.True(page.ShowsMessage);
        Assert.Equal("The service list could not be read: Access is denied.", page.MessageText);

        session.ServicesFailure = null; // the next read works again
        page.Refresh();
        Assert.True(page.ShowsTable);
    }

    [Fact]
    public void A_negative_duration_is_a_dash()
    {
        Assert.Equal(SensorFormatter.NotAvailable, ValueFormatter.FormatSpan(TimeSpan.FromSeconds(-1)));
    }
}
