using Helm.Core.Sensors;
using Helm.Runtime.Settings;

namespace Helm.Runtime.Tests;

public sealed class SettingsValidatorTests
{
    [Fact]
    public void Defaults_are_valid() => Assert.Empty(SettingsValidator.Validate(new HelmSettings()));

    [Fact]
    public void Non_default_test_settings_are_valid() =>
        Assert.Empty(SettingsValidator.Validate(SettingsTomlTests.NonDefaultSettings()));

    public static TheoryData<string, Action<HelmSettings>> InvalidCases() => new()
    {
        { "version", s => s.Version = 2 },
        { "version", s => s.Version = 0 },
        { "collection.fast_interval_milliseconds", s => s.Collection.FastIntervalMilliseconds = 49 },
        { "collection.slow_interval_milliseconds", s => s.Collection.SlowIntervalMilliseconds = 3_600_001 },
        { "collection.process_interval_milliseconds", s => s.Collection.ProcessIntervalMilliseconds = 0 },
        { "collection.run_mode", s => s.Collection.RunMode = (RunMode)42 },
        { "collection.per_process_history_threshold_percent", s => s.Collection.PerProcessHistoryThresholdPercent = double.NaN },
        { "collection.per_process_history_top_n", s => s.Collection.PerProcessHistoryTopN = -1 },
        { "collection.cpu_budget_percent", s => s.Collection.CpuBudgetPercent = -0.1 },
        { "collection.memory_budget_megabytes", s => s.Collection.MemoryBudgetMegabytes = -1 },
        { "collection.network_activity_interval_milliseconds", s => s.Collection.NetworkActivityIntervalMilliseconds = 10 },
        { "modules.enabled", s => s.Modules.Enabled[" "] = true },
        { "history.tier0_resolution_seconds", s => s.History.Tier0ResolutionSeconds = 0 },
        { "history.tier1_buckets", s => s.History.Tier1Buckets = 0 },
        { "history.tier2_resolution_seconds", s => s.History.Tier2ResolutionSeconds = 10 },
        { "history.max_disk_megabytes", s => s.History.MaxDiskMegabytes = 0 },
        { "history.directory", s => s.History.Directory = "relative/dir" },
        { "display.time_axis_knee_seconds", s => s.Display.TimeAxisKneeSeconds = 0 },
        { "display.time_axis_span_hours", s => s.Display.TimeAxisSpanHours = double.PositiveInfinity },
        { "display.accent", s => s.Display.Accent = "#12345" },
        { "display.accent", s => s.Display.Accent = "#GGGGGG" },
        { "display.metric_colors.cpu", s => s.Display.MetricColors["cpu"] = "blue" },
        { "display.density", s => s.Display.Density = (Density)9 },
        { "alerts.rules[0].id", s => s.Alerts.Rules.Add(new AlertRule { Sensor = "cpu/utilization" }) },
        { "alerts.rules[0].sensor", s => s.Alerts.Rules.Add(new AlertRule { Id = "a", Sensor = "" }) },
        { "alerts.rules[0].sensor", s => s.Alerts.Rules.Add(new AlertRule { Id = "a", Sensor = "role:NoSuchRole" }) },
        { "alerts.rules[0].sensor", s => s.Alerts.Rules.Add(new AlertRule { Id = "a", Sensor = "role:5" }) },
        { "alerts.rules[0].threshold", s => s.Alerts.Rules.Add(new AlertRule { Id = "a", Sensor = "x/y", Threshold = double.NaN }) },
        { "alerts.rules[0].threshold", s => s.Alerts.Rules.Add(new AlertRule { Id = "a", Sensor = "x/y", Threshold = double.NegativeInfinity }) },
        { "alerts.rules[0].duration_seconds", s => s.Alerts.Rules.Add(new AlertRule { Id = "a", Sensor = "x/y", DurationSeconds = -5 }) },
        {
            "alerts.rules[1].id", s =>
            {
                s.Alerts.Rules.Add(new AlertRule { Id = "a", Sensor = "x/y" });
                s.Alerts.Rules.Add(new AlertRule { Id = "a", Sensor = "x/z" });
            }
        },
        { "diagnosis.hang_threshold_milliseconds", s => s.Diagnosis.HangThresholdMilliseconds = 0 },
        { "diagnosis.incident_window_seconds", s => s.Diagnosis.IncidentWindowSeconds = 0 },
        { "diagnosis.tracing", s => s.Diagnosis.Tracing = (TracingMode)7 },
        { "history.process_history_megabytes", s => s.History.ProcessHistoryMegabytes = 0 },
        { "display.history_sensors[1]", s => s.Display.HistorySensors = ["cpu/utilization", " "] },
        { "display.history_sensors", s => s.Display.HistorySensors = null! },
        { "display.history_span", s => s.Display.HistorySpan = "2h" },
        { "display.history_span", s => s.Display.HistorySpan = null! },
        { "display.renderer", s => s.Display.Renderer = "vulkan" },
        { "display.renderer", s => s.Display.Renderer = null! },
        { "alerts.rules[0].severity", s => s.Alerts.Rules.Add(new AlertRule { Id = "a", Sensor = "x/y", Severity = (AlertSeverity)5 }) },
    };

    [Theory]
    [MemberData(nameof(InvalidCases))]
    public void Out_of_range_values_are_reported_with_their_path(string path, Action<HelmSettings> breakIt)
    {
        var settings = new HelmSettings();
        breakIt(settings);

        var errors = SettingsValidator.Validate(settings);

        var error = Assert.Single(errors);
        Assert.StartsWith(path + ":", error, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(50)]
    [InlineData(3_600_000)]
    public void Interval_limits_are_inclusive(int milliseconds)
    {
        var settings = new HelmSettings();
        settings.Collection.FastIntervalMilliseconds = milliseconds;

        Assert.Empty(SettingsValidator.Validate(settings));
    }

    [Theory]
    [InlineData("role:GpuTemperature", null, SensorRole.GpuTemperature)]
    [InlineData("ROLE:gputemperature", null, SensorRole.GpuTemperature)]
    [InlineData("cpu/utilization", "cpu/utilization", SensorRole.None)]
    [InlineData("  cpu/utilization ", "cpu/utilization", SensorRole.None)]
    public void Sensor_references_parse(string text, string? id, SensorRole role)
    {
        Assert.True(SettingsValidator.TryParseSensorReference(text, out var sensor, out var parsedRole));
        Assert.Equal(role, parsedRole);
        if (id is not null)
        {
            Assert.Equal(new SensorId(id), sensor);
        }
    }

    [Theory]
    [InlineData("#4FD1E0", true)]
    [InlineData("#abcdef", true)]
    [InlineData("4FD1E0", false)]
    [InlineData("#4FD1E", false)]
    [InlineData("#4FD1E00", false)]
    [InlineData(null, false)]
    public void Colors_must_be_hash_and_six_hex_digits(string? value, bool valid) =>
        Assert.Equal(valid, SettingsValidator.IsColor(value));
}
