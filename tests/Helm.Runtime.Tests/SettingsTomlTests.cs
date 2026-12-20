using Helm.Runtime.Settings;

namespace Helm.Runtime.Tests;

public sealed class SettingsTomlTests
{
    /// <summary>Every setting set to a non-default value, so a member the mapping drops shows up as a difference.</summary>
    internal static HelmSettings NonDefaultSettings()
    {
        var settings = new HelmSettings
        {
            Version = 1,
            Collection = new CollectionSettings
            {
                RunMode = RunMode.AlwaysOn,
                FastIntervalMilliseconds = 500,
                SlowIntervalMilliseconds = 20_000,
                ProcessIntervalMilliseconds = 3000,
                PerProcessHistory = false,
                PerProcessHistoryThresholdPercent = 2.5,
                PerProcessHistoryTopN = 7,
                BackgroundProcessIntervalMilliseconds = 45_000,
                CpuBudgetPercent = 0.25,
                MemoryBudgetMegabytes = 48,
                NetworkActivity = false,
                NetworkActivityIntervalMilliseconds = 45_000,
            },
            History = new HistorySettings
            {
                Enabled = false,
                Tier0ResolutionSeconds = 2,
                Tier0Buckets = 300,
                Tier1ResolutionSeconds = 20,
                Tier1Buckets = 360,
                Tier2ResolutionSeconds = 300,
                Tier2Buckets = 288,
                MaxDiskMegabytes = 99,
                Directory = OperatingSystem.IsWindows() ? @"D:\Data\HELM" : "/var/lib/helm",
                ProcessHistoryMegabytes = 3,
            },
            Display = new DisplaySettings
            {
                TimeAxisKneeSeconds = 12.5,
                TimeAxisSpanHours = 6,
                LogarithmicTimeByDefault = false,
                Accent = "#A1B2C3",
                MetricColors = { ["cpu"] = "#112233", ["gpu"] = "#ffeedd" },
                Density = Density.Compact,
                NetworkUnit = NetworkUnit.BytesPerSecond,
                TemperatureUnit = TemperatureUnit.Fahrenheit,
                OverviewTiles = ["gpu", "cpu"],
                ProcessColumns = ["name", "io"],
                GroupProcesses = false,
                HistorySensors = ["cpu/utilization", "memory/used"],
                HistorySpan = "max",
                HistoryLogarithmic = false,
                Renderer = "gpu",
            },
            Alerts = new AlertSettings
            {
                Enabled = false,
                DesktopNotifications = false,
                Rules =
                [
                    new AlertRule
                    {
                        Id = "cpu-hot", Name = "CPU \"hot\"", Enabled = false, Sensor = "role:CpuTotalUtilization",
                        Condition = AlertCondition.Above, Threshold = 90.5, DurationSeconds = 30,
                        Severity = AlertSeverity.Critical,
                    },
                    new AlertRule
                    {
                        Id = "disk", Name = "Disk free", Sensor = "storage/c_/free",
                        Condition = AlertCondition.Below, Threshold = -1.25, DurationSeconds = 0,
                    },
                ],
            },
            Diagnosis = new DiagnosisSettings
            {
                Tracing = TracingMode.AlwaysOnRingBuffer,
                HangThresholdMilliseconds = 750,
                IncidentWindowSeconds = 45,
            },
        };
        settings.Modules.Enabled["nvml"] = false;
        settings.Modules.Enabled["windows.gpu"] = true;
        return settings;
    }

    [Fact]
    public void Every_setting_survives_a_round_trip()
    {
        var original = NonDefaultSettings();

        var text = SettingsToml.Serialize(original);
        var back = SettingsToml.Deserialize(text);

        AssertEquivalent(original, back);
        Assert.Equal(text, SettingsToml.Serialize(back));
    }

    [Fact]
    public void Defaults_survive_a_round_trip()
    {
        var back = SettingsToml.Deserialize(SettingsToml.Serialize(new HelmSettings()));

        AssertEquivalent(new HelmSettings(), back);
    }

    [Fact]
    public void Enums_are_written_as_snake_case_names()
    {
        var text = SettingsToml.Serialize(NonDefaultSettings());

        Assert.Contains("run_mode = \"always_on\"", text, StringComparison.Ordinal);
        Assert.Contains("tracing = \"always_on_ring_buffer\"", text, StringComparison.Ordinal);
        Assert.Contains("network_unit = \"bytes_per_second\"", text, StringComparison.Ordinal);
        Assert.Contains("condition = \"below\"", text, StringComparison.Ordinal);
        Assert.Contains("severity = \"critical\"", text, StringComparison.Ordinal);
        Assert.Contains("severity = \"warning\"", text, StringComparison.Ordinal);
    }

    [Fact]
    public void New_settings_have_their_documented_keys_and_defaults()
    {
        var text = SettingsToml.Serialize(NonDefaultSettings());
        Assert.Contains("process_history_megabytes = 3", text, StringComparison.Ordinal);
        Assert.Contains("history_span = \"max\"", text, StringComparison.Ordinal);
        Assert.Contains("history_logarithmic = false", text, StringComparison.Ordinal);
        Assert.Contains("history_sensors = [", text, StringComparison.Ordinal);
        Assert.Contains("network_activity = false", text, StringComparison.Ordinal);
        Assert.Contains("network_activity_interval_milliseconds = 45000", text, StringComparison.Ordinal);

        // An old file without them gets the defaults.
        var old = SettingsToml.Deserialize("""
            [history]
            max_disk_megabytes = 16
            [display]
            accent = "#000000"
            [[alerts.rules]]
            id = "a"
            name = "A"
            sensor = "cpu/utilization"
            """);
        Assert.Equal(8, old.History.ProcessHistoryMegabytes);
        Assert.Empty(old.Display.HistorySensors);
        Assert.Equal("24h", old.Display.HistorySpan);
        Assert.True(old.Display.HistoryLogarithmic);
        Assert.Equal(AlertSeverity.Warning, Assert.Single(old.Alerts.Rules).Severity);
        Assert.True(old.Collection.NetworkActivity);
        Assert.Equal(30_000, old.Collection.NetworkActivityIntervalMilliseconds);
    }

    [Fact]
    public void Module_ids_with_dots_stay_one_key()
    {
        var text = SettingsToml.Serialize(NonDefaultSettings());

        Assert.Contains("\"windows.gpu\" = true", text, StringComparison.Ordinal);
        Assert.True(SettingsToml.Deserialize(text).Modules.Enabled["windows.gpu"]);
    }

    [Theory]
    [InlineData("with_session")]
    [InlineData("WithSession")]
    [InlineData("withsession")]
    [InlineData("WITH_SESSION")]
    public void Enum_names_are_read_in_any_spelling(string name)
    {
        var settings = SettingsToml.Deserialize($"[collection]\nrun_mode = \"{name}\"\n");

        Assert.Equal(RunMode.WithSession, settings.Collection.RunMode);
    }

    [Theory]
    [InlineData("run_mode = 1")]
    [InlineData("run_mode = \"1\"")]
    [InlineData("run_mode = \"sometimes\"")]
    public void Enum_numbers_and_unknown_names_are_rejected(string line)
    {
        Assert.Throws<Tomlyn.TomlException>(() => SettingsToml.Deserialize("[collection]\n" + line + "\n"));
    }

    [Fact]
    public void Unknown_keys_and_tables_are_ignored()
    {
        const string Text = """
            version = 1
            future_top_level = "x"

            [collection]
            fast_interval_milliseconds = 750
            some_new_option = true

            [brand_new_section]
            value = [1, 2, 3]
            """;

        var settings = SettingsToml.Deserialize(Text);

        Assert.Equal(750, settings.Collection.FastIntervalMilliseconds);
        Assert.Equal(10_000, settings.Collection.SlowIntervalMilliseconds);
    }

    [Fact]
    public void Missing_sections_keep_their_defaults()
    {
        var settings = SettingsToml.Deserialize("[display]\naccent = \"#000000\"\n");

        Assert.Equal("#000000", settings.Display.Accent);
        Assert.Equal(["cpu", "memory", "gpu", "network", "disk"], settings.Display.OverviewTiles);
        AssertEquivalent(new HelmSettings().Collection, settings.Collection);
        Assert.Empty(settings.Alerts.Rules);
    }

    [Fact]
    public void Clone_copies_every_setting_deeply()
    {
        var original = NonDefaultSettings();

        var copy = original.Clone();
        copy.Display.MetricColors["cpu"] = "#000000";
        copy.Alerts.Rules[0].Threshold = 1;
        copy.Modules.Enabled["nvml"] = true;
        copy.Display.HistorySensors.Add("gpu/x");

        AssertEquivalent(NonDefaultSettings(), original);
        Assert.Equal(SettingsToml.Serialize(original), SettingsToml.Serialize(original.Clone()));
    }

    /// <summary>Compares every member explicitly, so a member the TOML mapping drops cannot hide.</summary>
    internal static void AssertEquivalent(HelmSettings expected, HelmSettings actual)
    {
        Assert.Equal(expected.Version, actual.Version);
        AssertEquivalent(expected.Collection, actual.Collection);
        Assert.Equal(expected.Modules.Enabled.OrderBy(p => p.Key), actual.Modules.Enabled.OrderBy(p => p.Key));

        var h = (expected.History, actual.History);
        Assert.Equal(h.Item1.Enabled, h.Item2.Enabled);
        Assert.Equal(h.Item1.Tier0ResolutionSeconds, h.Item2.Tier0ResolutionSeconds);
        Assert.Equal(h.Item1.Tier0Buckets, h.Item2.Tier0Buckets);
        Assert.Equal(h.Item1.Tier1ResolutionSeconds, h.Item2.Tier1ResolutionSeconds);
        Assert.Equal(h.Item1.Tier1Buckets, h.Item2.Tier1Buckets);
        Assert.Equal(h.Item1.Tier2ResolutionSeconds, h.Item2.Tier2ResolutionSeconds);
        Assert.Equal(h.Item1.Tier2Buckets, h.Item2.Tier2Buckets);
        Assert.Equal(h.Item1.MaxDiskMegabytes, h.Item2.MaxDiskMegabytes);
        Assert.Equal(h.Item1.Directory, h.Item2.Directory);
        Assert.Equal(h.Item1.ProcessHistoryMegabytes, h.Item2.ProcessHistoryMegabytes);

        var d = (expected.Display, actual.Display);
        Assert.Equal(d.Item1.TimeAxisKneeSeconds, d.Item2.TimeAxisKneeSeconds);
        Assert.Equal(d.Item1.TimeAxisSpanHours, d.Item2.TimeAxisSpanHours);
        Assert.Equal(d.Item1.LogarithmicTimeByDefault, d.Item2.LogarithmicTimeByDefault);
        Assert.Equal(d.Item1.Accent, d.Item2.Accent);
        Assert.Equal(d.Item1.MetricColors.OrderBy(p => p.Key), d.Item2.MetricColors.OrderBy(p => p.Key));
        Assert.Equal(d.Item1.Density, d.Item2.Density);
        Assert.Equal(d.Item1.NetworkUnit, d.Item2.NetworkUnit);
        Assert.Equal(d.Item1.TemperatureUnit, d.Item2.TemperatureUnit);
        Assert.Equal(d.Item1.OverviewTiles, d.Item2.OverviewTiles);
        Assert.Equal(d.Item1.ProcessColumns, d.Item2.ProcessColumns);
        Assert.Equal(d.Item1.GroupProcesses, d.Item2.GroupProcesses);
        Assert.Equal(d.Item1.HistorySensors, d.Item2.HistorySensors);
        Assert.Equal(d.Item1.HistorySpan, d.Item2.HistorySpan);
        Assert.Equal(d.Item1.HistoryLogarithmic, d.Item2.HistoryLogarithmic);
        Assert.Equal(d.Item1.Renderer, d.Item2.Renderer);

        Assert.Equal(expected.Alerts.Enabled, actual.Alerts.Enabled);
        Assert.Equal(expected.Alerts.DesktopNotifications, actual.Alerts.DesktopNotifications);
        Assert.Equal(expected.Alerts.Rules.Count, actual.Alerts.Rules.Count);
        for (var i = 0; i < expected.Alerts.Rules.Count; i++)
        {
            var (e, a) = (expected.Alerts.Rules[i], actual.Alerts.Rules[i]);
            Assert.Equal(e.Id, a.Id);
            Assert.Equal(e.Name, a.Name);
            Assert.Equal(e.Enabled, a.Enabled);
            Assert.Equal(e.Sensor, a.Sensor);
            Assert.Equal(e.Condition, a.Condition);
            Assert.Equal(e.Threshold, a.Threshold);
            Assert.Equal(e.DurationSeconds, a.DurationSeconds);
            Assert.Equal(e.Severity, a.Severity);
        }

        Assert.Equal(expected.Diagnosis.Tracing, actual.Diagnosis.Tracing);
        Assert.Equal(expected.Diagnosis.HangThresholdMilliseconds, actual.Diagnosis.HangThresholdMilliseconds);
        Assert.Equal(expected.Diagnosis.IncidentWindowSeconds, actual.Diagnosis.IncidentWindowSeconds);
    }

    private static void AssertEquivalent(CollectionSettings expected, CollectionSettings actual)
    {
        Assert.Equal(expected.RunMode, actual.RunMode);
        Assert.Equal(expected.FastIntervalMilliseconds, actual.FastIntervalMilliseconds);
        Assert.Equal(expected.SlowIntervalMilliseconds, actual.SlowIntervalMilliseconds);
        Assert.Equal(expected.ProcessIntervalMilliseconds, actual.ProcessIntervalMilliseconds);
        Assert.Equal(expected.PerProcessHistory, actual.PerProcessHistory);
        Assert.Equal(expected.PerProcessHistoryThresholdPercent, actual.PerProcessHistoryThresholdPercent);
        Assert.Equal(expected.PerProcessHistoryTopN, actual.PerProcessHistoryTopN);
        Assert.Equal(expected.CpuBudgetPercent, actual.CpuBudgetPercent);
        Assert.Equal(expected.MemoryBudgetMegabytes, actual.MemoryBudgetMegabytes);
        Assert.Equal(expected.BackgroundProcessIntervalMilliseconds, actual.BackgroundProcessIntervalMilliseconds);
        Assert.Equal(expected.NetworkActivity, actual.NetworkActivity);
        Assert.Equal(expected.NetworkActivityIntervalMilliseconds, actual.NetworkActivityIntervalMilliseconds);
    }
}
