using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.LogicalTree;
using Helm.App.Tests.Shell;
using Helm.App.ViewModels;
using Helm.App.ViewModels.Pages;
using Helm.App.ViewModels.Settings;
using Helm.App.Views;
using Helm.App.Views.Settings;
using Helm.Runtime.Settings;

namespace Helm.App.Tests.Pages;

/// <summary>The Settings page in the real window; every test saves a frame to artifacts/ui-screenshots.</summary>
public sealed class SettingsViewTests
{
    private static SettingsPageViewModel OpenSettings(ShellFixture fixture, string section)
    {
        fixture.Click(fixture.Find<Button>("SettingsNavButton"));
        var page = Assert.IsType<SettingsPageViewModel>(fixture.ViewModel.CurrentPage);
        var button = fixture.All<Button>().Single(b => b.Classes.Contains("section") && (string?)b.Tag == section);
        fixture.Click(button);
        Assert.Equal(section, page.SelectedSection.Key);
        return page;
    }

    private static void AssertInsideWindow(ShellFixture fixture, Control control)
    {
        var bottomRight = control.TranslatePoint(new Point(control.Bounds.Width, control.Bounds.Height), fixture.Window)!.Value;
        Assert.True(bottomRight.X <= fixture.Window.Width + 0.5 && bottomRight.Y <= fixture.Window.Height + 0.5,
            $"{control.Name} ends at {bottomRight}");
    }

    [AvaloniaFact]
    public void Settings_modules_with_pending_changes_including_restart_required()
    {
        using var fixture = new ShellFixture();
        var page = OpenSettings(fixture, "modules");
        Assert.False(fixture.Find<ChangesBar>("ChangesBar").IsEffectivelyVisible);

        // Switch NVML off by clicking its switch, and the hardware monitors on.
        var switches = fixture.Find<ItemsControl>("ModuleList").GetLogicalDescendants().OfType<ToggleSwitch>().ToList();
        Assert.Equal(3, switches.Count);
        fixture.Click(switches[1]);
        page.Modules.Rows[2].IsEnabled = true;
        ShellFixture.Pump();

        Assert.Equal(2, page.Modules.ChangeCount);
        Assert.True(fixture.Find<ChangesBar>("ChangesBar").IsEffectivelyVisible);
        Assert.Equal("2 changes", fixture.Find<TextBlock>("ChangeCountText").Text);
        Assert.True(fixture.Find<Button>("RestartAndApplyButton").IsEffectivelyVisible);
        Assert.True(fixture.Find<Button>("ApplyButton").IsEffectivelyVisible);
        Assert.Empty(fixture.Session.ModuleCalls);
        AssertInsideWindow(fixture, fixture.Find<Button>("ApplyButton"));
        fixture.Save("Settings_modules_pending_restart");

        fixture.Click(fixture.Find<Button>("ApplyButton"));

        Assert.Single(fixture.Session.ModuleCalls);
        Assert.Equal(ModulesViewModel.ReleasedAtNextStartNote, fixture.Find<TextBlock>("RestartNoteText").Text);
        Assert.True(fixture.Find<Button>("RestartNowButton").IsEffectivelyVisible);
        Assert.False(fixture.Find<Button>("ApplyButton").IsEffectivelyVisible);
        fixture.Save("Settings_modules_applied_restart_note");

        fixture.Click(fixture.Find<Button>("RestartNowButton"));
        Assert.Single(fixture.Restart.Launches);
    }

    [AvaloniaFact]
    public void Settings_display_section()
    {
        using var fixture = new ShellFixture();
        var page = OpenSettings(fixture, "display");

        var network = (ChoiceField)page.Draft.Fields.Single(f => f.Path == "display.network_unit");
        network.Select(network.Options[1]);
        var knee = (NumberField)page.Draft.Fields.Single(f => f.Path == "display.time_axis_knee_seconds");
        knee.Text = "60";
        ShellFixture.Pump();

        Assert.Equal("2 changes", fixture.Find<TextBlock>("ChangeCountText").Text);
        Assert.False(fixture.Find<Button>("RestartAndApplyButton").IsEffectivelyVisible);
        Assert.Equal("2", page.Sections.Single(s => s.Key == "display").ChangeCountText);
        fixture.Save("Settings_display_section");

        // Apply switches the Overview's network rate to bytes.
        fixture.Click(fixture.Find<Button>("ApplyButton"));
        Assert.Equal(NetworkUnit.BytesPerSecond, fixture.Session.Settings.Display.NetworkUnit);
        var overview = fixture.All<Button>().Single(b => (string?)b.Tag == "overview");
        fixture.Click(overview);
        var card = fixture.All<VitalTile>().Select(t => t.DataContext).OfType<VitalViewModel>()
            .Single(v => v.Key == "network");
        Assert.EndsWith("B/s", card.Unit, StringComparison.Ordinal);
        Assert.DoesNotContain("bit", card.Unit, StringComparison.Ordinal);
    }

    [AvaloniaFact]
    public void Settings_display_scrolled_to_lists()
    {
        using var fixture = new ShellFixture();
        OpenSettings(fixture, "display");
        var scroller = fixture.Find<ScrollViewer>("SectionScroller");
        scroller.Offset = new Vector(0, scroller.Extent.Height);
        ShellFixture.Pump();

        fixture.Save("Settings_display_lists");
    }

    [AvaloniaFact]
    public void Settings_collection_with_validation_errors()
    {
        using var fixture = new ShellFixture();
        var page = OpenSettings(fixture, "collection");
        var fast = (NumberField)page.Draft.Fields.Single(f => f.Path == "collection.fast_interval_milliseconds");
        var top = (NumberField)page.Draft.Fields.Single(f => f.Path == "collection.per_process_history_top_n");

        fast.Text = "10";
        top.Text = "5000";
        ShellFixture.Pump();
        fixture.Click(fixture.Find<Button>("ApplyButton"));

        Assert.Equal("10 is outside 50 to 3600000.", fast.Error);
        Assert.Equal("5000 is outside 0 to 1000.", top.Error);
        var errors = fixture.All<TextBlock>().Where(t => t.Name == "ErrorText" && t.IsEffectivelyVisible).ToList();
        Assert.Equal(2, errors.Count);
        fixture.Save("Settings_collection_validation_errors");
    }

    [AvaloniaFact]
    public void Settings_history_restart_required()
    {
        using var fixture = new ShellFixture();
        var page = OpenSettings(fixture, "history");
        var buckets = (NumberField)page.Draft.Fields.Single(f => f.Path == "history.tier0_buckets");

        buckets.Text = "1200";
        ShellFixture.Pump();

        Assert.Equal("span 20 min", buckets.Hint);
        Assert.True(fixture.Find<Button>("RestartAndApplyButton").IsEffectivelyVisible);
        fixture.Save("Settings_history_restart_required");
    }

    [AvaloniaFact]
    public void Settings_alerts_editor()
    {
        var settings = new HelmSettings();
        settings.Alerts.Rules.Add(new AlertRule
        {
            Id = "gpu", Name = "Hot GPU", Sensor = "role:GpuTemperature", Threshold = 85, DurationSeconds = 30,
        });
        using var fixture = new ShellFixture(settings);
        var page = OpenSettings(fixture, "alerts");

        fixture.Click(fixture.Find<Button>("AddRuleButton"));
        Assert.True(fixture.Find<Border>("RuleEditor").IsEffectivelyVisible);
        var editor = page.Alerts.Rules.Editor!;
        fixture.Click(fixture.Find<TextBox>("RuleNameBox"));
        fixture.Type("Memory nearly full");
        fixture.Click(fixture.Find<TextBox>("SensorBox"));
        fixture.Type("memory");
        Assert.Equal("Memory nearly full", editor.Name);
        Assert.Equal("memory", editor.SensorText);
        Assert.NotEmpty(editor.Suggestions);
        editor.SelectedSuggestion = editor.Suggestions.First(s => s.Reference == "role:MemoryUsed");
        editor.ThresholdText = "60129542144";
        ShellFixture.Pump();

        Assert.Equal("B", editor.Unit);
        Assert.Equal("= 56.0 GiB", editor.ThresholdPreview);
        fixture.Save("Settings_alerts_editor");

        fixture.Click(fixture.Find<Button>("SaveRuleButton"));
        Assert.Equal(2, page.Alerts.Rules.Rows.Count);
        Assert.Equal("1 change", fixture.Find<TextBlock>("ChangeCountText").Text);
        fixture.Save("Settings_alerts_rules");
    }

    [AvaloniaFact]
    public void Settings_about_and_notices()
    {
        using var fixture = new ShellFixture();
        OpenSettings(fixture, "about");

        Assert.Equal("collector: in-process · not elevated", fixture.Find<TextBlock>("CollectorText").Text);
        Assert.Equal("0.07 % of one core", fixture.Find<TextBlock>("CpuUsageText").Text);
        fixture.Save("Settings_about");

        fixture.Find<ScrollViewer>("SectionScroller").ScrollToEnd();
        ShellFixture.Pump();
        fixture.Click(fixture.Find<Button>("NoticesButton"));
        Assert.True(fixture.Find<Panel>("NoticesDialog").IsEffectivelyVisible);
        fixture.Save("Settings_notices_dialog");

        fixture.Click(fixture.Find<Button>("CloseNoticesButton"));
        Assert.False(fixture.Find<Panel>("NoticesDialog").IsEffectivelyVisible);
    }

    [AvaloniaFact]
    public void Settings_fit_the_minimum_window_size()
    {
        using var fixture = new ShellFixture(width: 960, height: 600);
        var page = OpenSettings(fixture, "modules");
        page.Modules.Rows[1].IsEnabled = false;
        ShellFixture.Pump();

        AssertInsideWindow(fixture, fixture.Find<Button>("ApplyButton"));
        AssertInsideWindow(fixture, fixture.Find<Button>("RestartAndApplyButton"));
        fixture.Save("Settings_modules_960x600");
    }

    [AvaloniaFact]
    public void Keyboard_typing_in_a_number_field_updates_the_draft()
    {
        using var fixture = new ShellFixture();
        var page = OpenSettings(fixture, "diagnosis");
        var hang = (NumberField)page.Draft.Fields.Single(f => f.Path == "diagnosis.hang_threshold_milliseconds");
        var box = fixture.All<TextBox>().First(t => ReferenceEquals(t.DataContext, hang));

        fixture.Click(box);
        box.SelectAll();
        fixture.Type("750");

        Assert.Equal("750", hang.Text);
        Assert.True(hang.IsChanged);
        fixture.Key(Key.Tab);
        fixture.Save("Settings_diagnosis_edited");
    }
}
