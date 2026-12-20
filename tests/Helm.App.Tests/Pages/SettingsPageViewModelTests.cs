using Helm.App.Tests.Shell;
using Helm.App.ViewModels;
using Helm.App.ViewModels.Pages;
using Helm.App.ViewModels.Settings;
using Helm.Runtime;
using Helm.Runtime.Settings;

namespace Helm.App.Tests.Pages;

public sealed class SettingsModulesTests
{
    private static (RecordingSession Session, SettingsPageViewModel Page, TestRestart Restart) Create()
    {
        var session = new RecordingSession();
        var restart = new TestRestart();
        var page = new SettingsPageViewModel(session, TestData.Inline, restart.Restart, () => "notices");
        return (session, page, restart);
    }

    [Fact]
    public void One_row_per_module_with_state_chips_cost_and_providers()
    {
        var (session, page, _) = Create();
        using var _session = session;
        using var _page = page;

        var rows = page.Modules.Rows;
        Assert.Equal(["cpu", "nvml", "windows.sensors"], rows.Select(r => r.Id));
        var nvml = rows[1];
        Assert.Equal("NVIDIA GPUs (NVML)", nvml.Name);
        Assert.True(nvml.IsEnabled);
        Assert.True(nvml.IsLoaded);
        Assert.False(nvml.IsOff);
        Assert.Equal("~14 MiB memory", nvml.Cost);
        Assert.Equal("nvml-gpu · nvml-power", nvml.ProvidersText);
        Assert.True(rows[2].IsOff);
        Assert.False(rows[2].HasProviders);
        Assert.False(page.Modules.IsBarVisible);
        Assert.Equal("modules", page.SelectedSection.Key);
        Assert.Same(page.Modules, page.SelectedSection.Changes);
    }

    [Fact]
    public void Switching_does_not_apply_until_Apply_and_applies_only_the_changes()
    {
        var (session, page, _) = Create();
        using var _session = session;
        using var _page = page;
        var sensors = page.Modules.Rows[2];

        sensors.IsEnabled = true;

        Assert.Empty(session.ModuleCalls);
        Assert.Equal(1, page.Modules.ChangeCount);
        Assert.Equal("1 change", page.Modules.ChangeText);
        Assert.True(page.Modules.CanApply);
        Assert.False(page.Modules.OffersRestart); // switching on never needs a restart
        Assert.Equal(1, page.Sections[0].ChangeCount);

        page.Modules.ApplyCommand.Execute(null);

        var call = Assert.Single(session.ModuleCalls);
        Assert.Equal(new Dictionary<string, bool> { ["windows.sensors"] = true }, call);
        Assert.Equal(0, page.Modules.ChangeCount);
        Assert.True(sensors.IsLoaded);
        Assert.Equal(["Hardware monitors turned on."], page.Modules.Messages);
        Assert.Null(page.Modules.RestartNote);
        Assert.Equal(0, page.Sections[0].ChangeCount);
    }

    [Fact]
    public void Turning_off_a_loaded_native_module_offers_restart_and_notes_it_after_apply()
    {
        var (session, page, restart) = Create();
        using var _session = session;
        using var _page = page;
        var nvml = page.Modules.Rows[1];

        nvml.IsEnabled = false;

        Assert.True(nvml.NeedsRestartToRelease);
        Assert.True(page.Modules.OffersRestart);
        Assert.True(page.Modules.ShowRestartAndApply);

        page.Modules.ApplyCommand.Execute(null);

        Assert.False(nvml.IsLoaded);
        Assert.True(nvml.IsRestartPending);
        Assert.Equal(ModulesViewModel.ReleasedAtNextStartNote, page.Modules.RestartNote);
        Assert.Equal("Turned off. Its memory is released when HELM restarts.", page.Modules.RestartNote);
        Assert.True(page.Modules.ShowRestartNow);
        Assert.Empty(restart.Launches); // Apply alone never restarts

        page.Modules.RestartNowCommand.Execute(null);

        var launch = Assert.Single(restart.Launches);
        Assert.Equal("C:/apps/helm/helm.exe", launch.Path);
        Assert.Equal(["--demo"], launch.Arguments);
    }

    [Fact]
    public void Restart_and_apply_applies_first_then_restarts()
    {
        var (session, page, restart) = Create();
        using var _session = session;
        using var _page = page;
        page.Modules.Rows[1].IsEnabled = false;

        page.Modules.RestartAndApplyCommand.Execute(null);

        Assert.Equal(new Dictionary<string, bool> { ["nvml"] = false }, Assert.Single(session.ModuleCalls));
        Assert.Equal(1, restart.Shutdowns);
        Assert.Single(restart.Launches);
    }

    [Fact]
    public void Turning_off_a_module_without_native_code_offers_no_restart()
    {
        var (session, page, _) = Create();
        using var _session = session;
        using var _page = page;

        page.Modules.Rows[0].IsEnabled = false;

        Assert.False(page.Modules.OffersRestart);
        page.Modules.ApplyCommand.Execute(null);
        Assert.Null(page.Modules.RestartNote);
    }

    [Fact]
    public void Revert_restores_the_switches_without_calling_the_session()
    {
        var (session, page, _) = Create();
        using var _session = session;
        using var _page = page;
        page.Modules.Rows[0].IsEnabled = false;
        page.Modules.Rows[2].IsEnabled = true;
        Assert.Equal("2 changes", page.Modules.ChangeText);

        page.Modules.RevertCommand.Execute(null);

        Assert.Equal(0, page.Modules.ChangeCount);
        Assert.True(page.Modules.Rows[0].IsEnabled);
        Assert.False(page.Modules.Rows[2].IsEnabled);
        Assert.Empty(session.ModuleCalls);
    }
}

public sealed class SettingsDraftTests
{
    private static (RecordingSession Session, SettingsPageViewModel Page, TestRestart Restart) Create(
        HelmSettings? settings = null)
    {
        var session = new RecordingSession(settings: settings);
        var restart = new TestRestart();
        var page = new SettingsPageViewModel(session, TestData.Inline, restart.Restart, () => "notices");
        return (session, page, restart);
    }

    private static T Field<T>(SettingsPageViewModel page, string path)
        where T : SettingField =>
        (T)page.Draft.Fields.Single(f => f.Path == path);

    [Fact]
    public void Every_field_path_is_a_real_settings_path()
    {
        var (session, page, _) = Create();
        using var _session = session;
        using var _page = page;

        // Paths must match the validator's, or errors could not be mapped: each field changes exactly what it names.
        var defaults = new HelmSettings();
        foreach (var field in page.Draft.Fields)
        {
            Assert.False(field.Differs(defaults, defaults.Clone()), field.Path);
            Assert.Matches("^(collection|history|display|alerts|diagnosis)\\.[a-z0-9_]+$", field.Path);
        }

        Assert.Equal(page.Draft.Fields.Count, page.Draft.Fields.Select(f => f.Path).Distinct().Count());
    }

    [Fact]
    public void An_edit_counts_as_a_change_and_Apply_sends_the_draft()
    {
        var (session, page, _) = Create();
        using var _session = session;
        using var _page = page;
        page.SelectSection("collection");
        var fast = Field<NumberField>(page, "collection.fast_interval_milliseconds");

        fast.Text = "500";

        Assert.True(fast.IsChanged);
        Assert.Equal(1, page.Draft.ChangeCount);
        Assert.Equal(1, page.Sections.Single(s => s.Key == "collection").ChangeCount);
        Assert.Same(page.Draft, page.SelectedSection.Changes);
        Assert.Empty(session.SettingsCalls); // nothing applies before Apply

        page.Draft.ApplyCommand.Execute(null);

        Assert.Equal(500, Assert.Single(session.SettingsCalls).Collection.FastIntervalMilliseconds);
        Assert.Equal(500, session.Settings.Collection.FastIntervalMilliseconds);
        Assert.Equal(0, page.Draft.ChangeCount);
        Assert.False(fast.IsChanged);
        Assert.Equal(["Applied."], page.Draft.Messages);
    }

    [Fact]
    public void Validation_errors_land_on_the_field_named_by_their_path()
    {
        var (session, page, _) = Create();
        using var _session = session;
        using var _page = page;
        var fast = Field<NumberField>(page, "collection.fast_interval_milliseconds");
        var knee = Field<NumberField>(page, "display.time_axis_knee_seconds");

        fast.Text = "10";
        knee.Text = "999999";
        page.Draft.ApplyCommand.Execute(null);

        Assert.Single(session.SettingsCalls);
        Assert.Equal(1000, session.Settings.Collection.FastIntervalMilliseconds); // nothing was applied
        Assert.Equal("10 is outside 50 to 3600000.", fast.Error);
        Assert.StartsWith("999999 is outside", knee.Error, StringComparison.Ordinal);
        Assert.Empty(page.Draft.Errors);
        Assert.Equal(2, page.Draft.ChangeCount); // the edits stay for the user to fix

        fast.Text = "100";
        Assert.Null(fast.Error); // typing clears the stale message
    }

    [Fact]
    public void Errors_without_a_matching_field_are_listed_in_the_bar()
    {
        var (session, page, _) = Create();
        using var _session = session;
        using var _page = page;
        session.ExtraErrors = static _ => ["The settings could not be saved to C:/x/settings.toml: access denied"];
        Field<NumberField>(page, "collection.slow_interval_milliseconds").Text = "20000";

        page.Draft.ApplyCommand.Execute(null);

        Assert.Equal(["The settings could not be saved to C:/x/settings.toml: access denied"], page.Draft.Errors);
        Assert.True(page.Draft.IsBarVisible);
    }

    [Theory]
    [InlineData("collection.fast_interval_milliseconds: 0 is outside 50 to 3600000.",
        "collection.fast_interval_milliseconds", "0 is outside 50 to 3600000.")]
    [InlineData("alerts.rules[2].sensor: 'x' is neither", "alerts.rules[2].sensor", "'x' is neither")]
    [InlineData("history.directory: must be empty (the default location) or a full path.", "history.directory",
        "Must be empty (the default location) or a full path.")]
    [InlineData("The settings could not be saved to C:/x: denied", null,
        "The settings could not be saved to C:/x: denied")]
    public void Error_messages_split_into_path_and_text(string error, string? path, string message)
    {
        var (actualPath, actualMessage) = SettingsDraft.SplitError(error);
        Assert.Equal(path, actualPath);
        Assert.Equal(message, actualMessage);
    }

    [Fact]
    public void Text_that_is_not_a_number_blocks_Apply()
    {
        var (session, page, _) = Create();
        using var _session = session;
        using var _page = page;
        var topN = Field<NumberField>(page, "collection.per_process_history_top_n");

        topN.Text = "ten";

        Assert.Equal("Enter a whole number.", topN.Error);
        Assert.True(topN.HasInputError);
        Assert.False(page.Draft.CanApply);
        page.Draft.ApplyCommand.Execute(null);
        Assert.Empty(session.SettingsCalls);

        topN.Text = "2.5";
        Assert.Equal("Enter a whole number.", topN.Error);
        topN.Text = "12";
        Assert.Null(topN.Error);
        Assert.True(page.Draft.CanApply);
    }

    [Fact]
    public void Revert_returns_every_field_to_the_applied_settings()
    {
        var (session, page, _) = Create();
        using var _session = session;
        using var _page = page;
        var fast = Field<NumberField>(page, "collection.fast_interval_milliseconds");
        var network = Field<ChoiceField>(page, "display.network_unit");
        fast.Text = "250";
        network.Select(network.Options[1]);
        Assert.Equal(2, page.Draft.ChangeCount);

        page.Draft.RevertCommand.Execute(null);

        Assert.Equal("1000", fast.Text);
        Assert.Equal("bit/s", network.SelectedLabel);
        Assert.Equal(0, page.Draft.ChangeCount);
        Assert.Empty(session.SettingsCalls);
    }

    [Fact]
    public void Restart_only_settings_offer_restart_and_apply_and_list_what_waits()
    {
        var (session, page, restart) = Create();
        using var _session = session;
        using var _page = page;
        session.RestartRequired = static s => s.History.MaxDiskMegabytes != 32
            ? ["history.max_disk_megabytes (the history starts over with the new size)"]
            : [];
        var size = Field<NumberField>(page, "history.max_disk_megabytes");

        Field<NumberField>(page, "collection.fast_interval_milliseconds").Text = "2000";
        Assert.False(page.Draft.OffersRestart);
        size.Text = "64";
        Assert.True(size.RequiresRestart);
        Assert.True(page.Draft.OffersRestart);
        Assert.True(page.Draft.ShowRestartAndApply);

        page.Draft.ApplyCommand.Execute(null);

        Assert.Equal(["Takes effect after a restart: history.max_disk_megabytes (the history starts over with the new size)"],
            page.Draft.Messages);
        Assert.Equal("Saved. These settings take effect when HELM restarts.", page.Draft.RestartNote);
        Assert.True(page.Draft.ShowRestartNow);
        Assert.Empty(restart.Launches);

        size.Text = "128";
        page.Draft.RestartAndApplyCommand.Execute(null);
        Assert.Equal(128, session.Settings.History.MaxDiskMegabytes);
        Assert.Single(restart.Launches);
    }

    [Fact]
    public void A_hand_edited_file_updates_untouched_fields_and_keeps_edits()
    {
        var (session, page, _) = Create();
        using var _session = session;
        using var _page = page;
        var fast = Field<NumberField>(page, "collection.fast_interval_milliseconds");
        var network = Field<ChoiceField>(page, "display.network_unit");
        fast.Text = "750";

        session.EditFile(static s =>
        {
            s.Display.NetworkUnit = NetworkUnit.BytesPerSecond;
            s.Collection.FastIntervalMilliseconds = 3000;
        });

        Assert.Equal("byte/s", network.SelectedLabel);
        Assert.False(network.IsChanged);
        Assert.Equal("750", fast.Text); // the user's edit wins over the file until Apply or Revert
        Assert.True(fast.IsChanged);
        Assert.Equal(1, page.Draft.ChangeCount);
    }

    [Fact]
    public void Apply_keeps_modules_switched_since_the_draft_was_made()
    {
        var (session, page, _) = Create();
        using var _session = session;
        using var _page = page;
        Field<ToggleField>(page, "display.group_processes").IsOn = false;

        page.Modules.Rows[1].IsEnabled = false;
        page.Modules.ApplyCommand.Execute(null);
        page.Draft.ApplyCommand.Execute(null);

        var applied = Assert.Single(session.SettingsCalls);
        Assert.False(applied.Modules.Enabled["nvml"]);
        Assert.False(applied.Display.GroupProcesses);
    }

    [Fact]
    public void Ordered_lists_move_and_switch_entries()
    {
        var (session, page, _) = Create();
        using var _session = session;
        using var _page = page;
        var tiles = Field<OrderedListField>(page, "display.overview_tiles");
        Assert.Equal(["cpu", "memory", "gpu", "network", "disk"], tiles.SelectedKeys);

        tiles.Items[2].MoveUpCommand.Execute(null); // gpu before memory
        tiles.Items[4].IsIncluded = false; // no disk tile
        page.Draft.ApplyCommand.Execute(null);

        Assert.Equal(["cpu", "gpu", "memory", "network"], session.Settings.Display.OverviewTiles);
        Assert.False(tiles.Items[0].CanMoveUp);
        Assert.False(tiles.Items[^1].CanMoveDown);

        var columns = Field<OrderedListField>(page, "display.process_columns");
        Assert.Equal(["name", "pid", "cpu", "memory"], columns.SelectedKeys);
        Assert.Contains(columns.Items, i => i.Key == "working-set" && !i.IsIncluded);
    }

    [Fact]
    public void Process_columns_use_the_chooser_names_grouped_by_section()
    {
        var (session, page, _) = Create();
        using var _session = session;
        using var _page = page;
        var columns = Field<OrderedListField>(page, "display.process_columns");

        // The chooser's names, not the short upper-case headers ("MEMORY", "WS DELTA").
        Assert.Equal("Memory (private)", columns.Items.Single(i => i.Key == "memory").Label);
        Assert.Equal("Working set delta", columns.Items.Single(i => i.Key == "working-set-delta").Label);

        // Shown columns first under "Shown", then the hidden ones under their sections, in section order.
        Assert.Equal(["name", "pid", "cpu", "memory"], columns.Items.Take(4).Select(static i => i.Key));
        Assert.Equal(OrderedListField.ShownHeader, columns.Items[0].Header);
        Assert.All(columns.Items.Skip(1).Take(3), static i => Assert.Null(i.Header));
        var headers = columns.Items.Where(static i => i.HasHeader).Select(static i => i.Header).ToList();
        Assert.Equal(["Shown", "Usage", "Memory", "I/O", "Identity", "Advanced"], headers);
        Assert.All(columns.Items.Skip(4), static i => Assert.False(i.CanMoveUp || i.CanMoveDown));

        // Switching a column on moves it to the end of the shown block; off, back to its section.
        var threads = columns.Items.Single(i => i.Key == "threads");
        threads.IsIncluded = true;
        Assert.Equal(["name", "pid", "cpu", "memory", "threads"], columns.SelectedKeys);
        Assert.Same(threads, columns.Items[4]);
        Assert.True(threads.CanMoveUp);
        var memory = columns.Items.Single(i => i.Key == "memory");
        memory.IsIncluded = false;
        Assert.Equal(["name", "pid", "cpu", "threads"], columns.SelectedKeys);
        Assert.Equal("Memory", columns.Items.First(i => !i.IsIncluded && i.Group == "Memory").Header);
        Assert.Same(memory, columns.Items.First(i => !i.IsIncluded && i.Group == "Memory"));
    }

    [Fact]
    public void Display_changes_apply_live_to_the_overview_and_the_shell()
    {
        using var session = new RecordingSession();
        var restart = new TestRestart();
        using var shell = new MainViewModel(session, TestData.Inline, restart.Restart, static (_, _) => new Done());
        using var page = new SettingsPageViewModel(session, TestData.Inline, restart.Restart);
        var overview = Assert.IsType<OverviewViewModel>(shell.CurrentPage);
        Assert.Equal("Mbit/s", overview.NetworkUnit);
        var network = Field<ChoiceField>(page, "display.network_unit");
        var density = Field<ChoiceField>(page, "display.density");
        var accent = Field<ColorField>(page, "display.accent");

        network.Select(network.Options[1]);
        density.Select(density.Options[1]);
        accent.Text = "#FF8800";
        page.Draft.ApplyCommand.Execute(null);

        Assert.EndsWith("B/s", overview.NetworkUnit, StringComparison.Ordinal);
        Assert.True(shell.IsCompact);
        Assert.Equal(Avalonia.Media.Color.Parse("#FF8800"), shell.Accent);
    }

    [Fact]
    public void Invalid_accent_is_reported_on_the_accent_field()
    {
        var (session, page, _) = Create();
        using var _session = session;
        using var _page = page;
        var accent = Field<ColorField>(page, "display.accent");

        accent.Text = "teal";
        page.Draft.ApplyCommand.Execute(null);

        Assert.Equal("'teal' is not a colour of the form #RRGGBB.", accent.Error);
        Assert.Equal(Avalonia.Media.Brushes.Transparent, accent.Swatch);
    }

    private sealed class Done : IDisposable
    {
        public void Dispose()
        {
        }
    }
}

public sealed class SettingsAlertsTests
{
    private static (RecordingSession Session, SettingsPageViewModel Page) Create()
    {
        var session = new RecordingSession();
        var page = new SettingsPageViewModel(session, TestData.Inline, new TestRestart().Restart, () => "notices");
        page.SelectSection("alerts");
        return (session, page);
    }

    [Fact]
    public void A_new_rule_is_edited_in_the_sensor_unit_and_applied_with_the_draft()
    {
        var (session, page) = Create();
        using var _session = session;
        using var _page = page;
        var rules = page.Alerts.Rules;

        rules.AddCommand.Execute(null);
        var editor = Assert.IsType<AlertRuleEditorViewModel>(rules.Editor);
        editor.Name = "CPU busy";
        editor.SensorText = "cpu";
        Assert.Contains(editor.Suggestions, s => s.Reference == "role:CpuTotalUtilization");
        editor.SelectedSuggestion = editor.Suggestions.First(s => s.Reference == "role:CpuTotalUtilization");
        Assert.Equal("role:CpuTotalUtilization", editor.SensorText);
        Assert.Equal("%", editor.Unit);
        editor.ThresholdText = "90";
        Assert.Equal("= 90.0 %", editor.ThresholdPreview);
        editor.DurationText = "60";
        editor.SaveCommand.Execute(null);

        Assert.Null(rules.Editor);
        var row = Assert.Single(rules.Rows);
        Assert.Equal("CPU busy", row.Name);
        Assert.Equal("CPU total utilization (role) above 90.0 % for 1 min", row.Summary);
        Assert.Equal(1, page.Draft.ChangeCount);
        Assert.Equal(1, page.Sections.Single(s => s.Key == "alerts").ChangeCount);

        page.Draft.ApplyCommand.Execute(null);

        var saved = Assert.Single(session.Settings.Alerts.Rules);
        Assert.Equal("rule-1", saved.Id);
        Assert.Equal("role:CpuTotalUtilization", saved.Sensor);
        Assert.Equal(90, saved.Threshold);
        Assert.Equal(AlertCondition.Above, saved.Condition);
        Assert.Equal(60, saved.DurationSeconds);
    }

    [Fact]
    public void The_editor_checks_its_input_before_saving()
    {
        var (session, page) = Create();
        using var _session = session;
        using var _page = page;
        page.Alerts.Rules.AddCommand.Execute(null);
        var editor = page.Alerts.Rules.Editor!;

        editor.SensorText = "role:NoSuchRole";
        editor.SaveCommand.Execute(null);
        Assert.StartsWith("Pick a sensor", editor.Error, StringComparison.Ordinal);

        editor.SensorText = "role:MemoryUsed";
        editor.ThresholdText = "lots";
        editor.SaveCommand.Execute(null);
        Assert.Equal("Enter the threshold as a number in B.", editor.Error);

        editor.ThresholdText = "8589934592";
        Assert.Equal("= 8.0 GiB", editor.ThresholdPreview);
        editor.Conditions[1].SelectCommand.Execute(null);
        editor.SaveCommand.Execute(null);
        Assert.Null(page.Alerts.Rules.Editor);
        Assert.Equal(AlertCondition.Below, page.Draft.Edited.Alerts.Rules[0].Condition);
    }

    [Fact]
    public void Rule_errors_show_on_their_row_and_rules_can_be_switched_and_deleted()
    {
        var settings = new HelmSettings();
        settings.Alerts.Rules.Add(new AlertRule { Id = "a", Name = "Hot GPU", Sensor = "role:GpuTemperature", Threshold = 85 });
        settings.Alerts.Rules.Add(new AlertRule { Id = "b", Name = "Low memory", Sensor = "role:MemoryAvailable", Threshold = 1e9, Condition = AlertCondition.Below });
        using var session = new RecordingSession(settings: settings);
        using var page = new SettingsPageViewModel(session, TestData.Inline, new TestRestart().Restart, () => "");
        var rules = page.Alerts.Rules;
        Assert.Equal(["Hot GPU", "Low memory"], rules.Rows.Select(r => r.Name));

        rules.Rows[0].IsEnabled = false;
        session.ExtraErrors = static _ => ["alerts.rules[1].threshold: must be a finite number."];
        page.Draft.ApplyCommand.Execute(null);

        Assert.Null(rules.Rows[0].Error);
        Assert.Equal("Must be a finite number.", rules.Rows[1].Error);
        Assert.Empty(page.Draft.Errors);

        session.ExtraErrors = static _ => [];
        rules.Rows[1].DeleteCommand.Execute(null);
        page.Draft.ApplyCommand.Execute(null);
        var left = Assert.Single(session.Settings.Alerts.Rules);
        Assert.Equal("a", left.Id);
        Assert.False(left.Enabled);
    }

    [Fact]
    public void Editing_or_switching_a_critical_rule_keeps_its_severity()
    {
        // Regression: the editor and the rule list copied rules field by field without the severity, so any edit of
        // a critical rule saved it as a warning.
        var settings = new HelmSettings();
        settings.Alerts.Rules.Add(new AlertRule
        {
            Id = "a", Name = "Hot GPU", Sensor = "role:GpuTemperature", Threshold = 85, Severity = AlertSeverity.Critical,
        });
        settings.Alerts.Rules.Add(new AlertRule
        {
            Id = "b", Name = "CPU busy", Sensor = "role:CpuTotalUtilization", Threshold = 90,
            Severity = AlertSeverity.Critical,
        });
        using var session = new RecordingSession(settings: settings);
        using var page = new SettingsPageViewModel(session, TestData.Inline, new TestRestart().Restart, () => "");
        var rules = page.Alerts.Rules;

        rules.Rows[0].EditCommand.Execute(null);
        rules.Editor!.ThresholdText = "80";
        rules.Editor.SaveCommand.Execute(null);
        rules.Rows[1].IsEnabled = false;
        page.Draft.ApplyCommand.Execute(null);

        Assert.All(session.Settings.Alerts.Rules, static r => Assert.Equal(AlertSeverity.Critical, r.Severity));
        Assert.Equal(80, session.Settings.Alerts.Rules[0].Threshold);
        Assert.False(session.Settings.Alerts.Rules[1].Enabled);
    }

    [Fact]
    public void Firing_and_recent_alerts_are_listed_newest_first_with_firing_on_top()
    {
        var (session, page) = Create();
        using var _session = session;
        using var _page = page;
        Assert.False(page.Alerts.HasRecent);
        var cpu = session.Latest.Catalog.FindFirst(Core.Sensors.SensorRole.CpuTotalUtilization)!;

        session.RaiseAlert(new AlertEvent("old", "Old", cpu.Id, 95, TestData.Start.AddMinutes(-10), TestData.Start.AddMinutes(-9)));
        session.RaiseAlert(new AlertEvent("now", "CPU busy", cpu.Id, 96.4, TestData.Start.AddMinutes(-2), null));

        Assert.Equal(["CPU busy", "Old"], page.Alerts.Recent.Select(a => a.RuleName));
        Assert.Equal("96.4 %", page.Alerts.Recent[0].ValueText);
        Assert.StartsWith("ended ", page.Alerts.Recent[1].StatusText, StringComparison.Ordinal);
    }
}

public sealed class SettingsAboutTests
{
    [Fact]
    public void About_shows_version_platform_collector_and_what_HELM_costs()
    {
        using var session = new RecordingSession();
        using var page = new SettingsPageViewModel(session, TestData.Inline, new TestRestart().Restart, () => "MIT …");
        page.SelectSection("about");
        var about = page.About;

        Assert.NotEqual("", about.Version);
        Assert.StartsWith("windows · Demo", about.Platform, StringComparison.Ordinal);
        Assert.Equal("collector: in-process · not elevated", about.Collector);
        Assert.Equal("0.07 % of one core", about.CpuText);
        Assert.Equal("21.0 MiB private", about.MemoryText);
        Assert.Equal("32.0 MiB", about.HistoryFileText);
        Assert.Equal("0.42 ms per sample", about.TickText);
        Assert.Null(page.SelectedSection.Changes);

        about.OpenNoticesCommand.Execute(null);
        Assert.True(about.IsNoticesOpen);
        Assert.Equal("MIT …", about.NoticesText);
    }

    [Fact]
    public void Unmeasured_usage_shows_dashes_never_zero()
    {
        using var session = new RecordingSession { Usage = new ResourceUsage(double.NaN, 0, 0, 0, TimeSpan.Zero) };
        using var page = new SettingsPageViewModel(session, TestData.Inline, new TestRestart().Restart, () => "");

        Assert.Equal("— of one core", page.About.CpuText);
        Assert.Equal("— private", page.About.MemoryText);
        Assert.Equal("—", page.About.HistoryFileText);
        Assert.Equal("—", page.About.TickText);
    }

    [Fact]
    public void Usage_refreshes_every_few_seconds_while_About_is_visible()
    {
        using var session = new RecordingSession();
        using var page = new SettingsPageViewModel(session, TestData.Inline, new TestRestart().Restart, () => "");
        page.SetActive(true);
        page.SelectSection("about");
        var calls = session.ResourceUsageCalls;

        session.Advance(10);

        // 10 samples, one read per 3 s.
        Assert.InRange(session.ResourceUsageCalls - calls, 3, 4);

        page.SelectSection("modules");
        calls = session.ResourceUsageCalls;
        session.Advance(10);
        Assert.Equal(calls, session.ResourceUsageCalls); // not visible: no reads
    }
}
