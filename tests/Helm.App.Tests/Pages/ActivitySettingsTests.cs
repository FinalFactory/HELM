using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Helm.App.Tests.Shell;
using Helm.App.ViewModels.Pages;
using Helm.App.ViewModels.Settings;
using Helm.Runtime.Settings;

namespace Helm.App.Tests.Pages;

/// <summary>Settings → Collection → Network activity (enable, scan interval) and how the page follows it.</summary>
public sealed class ActivitySettingsTests
{
    private static SettingsPageViewModel Settings(RecordingSession session) =>
        new(session, TestData.Inline, new TestRestart().Restart, () => "notices");

    [Fact]
    public void Collection_has_a_network_activity_group_that_applies_both_settings()
    {
        using var session = new RecordingSession();
        using var page = Settings(session);
        page.SelectSection("collection");
        var group = page.Collection.Groups.Single(g => g.Title == "NETWORK ACTIVITY");
        var enabled = Assert.IsType<ToggleField>(group.Fields[0]);
        var interval = Assert.IsType<NumberField>(group.Fields[1]);
        Assert.Equal("collection.network_activity", enabled.Path);
        Assert.Equal("collection.network_activity_interval_milliseconds", interval.Path);
        Assert.True(enabled.IsOn);
        var defaultInterval = new HelmSettings().Collection.NetworkActivityIntervalMilliseconds;
        Assert.Equal(defaultInterval.ToString(System.Globalization.CultureInfo.InvariantCulture), interval.Text);
        Assert.True(enabled.HasCost);

        enabled.IsOn = false;
        interval.Text = "60000";
        Assert.Equal(2, page.Collection.ChangeCount);
        page.Draft.ApplyCommand.Execute(null);

        var applied = Assert.Single(session.SettingsCalls).Collection;
        Assert.False(applied.NetworkActivity);
        Assert.Equal(60_000, applied.NetworkActivityIntervalMilliseconds);
    }

    [Fact]
    public void An_interval_out_of_range_shows_the_validators_error_on_the_field()
    {
        using var session = new RecordingSession();
        using var page = Settings(session);
        var interval = (NumberField)page.Draft.Fields.Single(f => f.Path == "collection.network_activity_interval_milliseconds");

        interval.Text = "10";
        page.Draft.ApplyCommand.Execute(null);

        Assert.StartsWith("10 is outside", interval.Error, StringComparison.Ordinal);
        Assert.Equal(new HelmSettings().Collection.NetworkActivityIntervalMilliseconds,
            session.Settings.Collection.NetworkActivityIntervalMilliseconds);
    }

    [Fact]
    public void The_page_scans_as_often_as_the_collector_records_while_a_window_is_open()
    {
        var settings = new HelmSettings();
        Assert.Equal(TimeSpan.FromSeconds(2), ActivitySettings.ScanInterval(settings));
        settings.Collection.NetworkActivityIntervalMilliseconds = 1500;
        Assert.Equal(TimeSpan.FromMilliseconds(1500), ActivitySettings.ScanInterval(settings));
        settings.Collection.NetworkActivityIntervalMilliseconds = 100;
        Assert.Equal(TimeSpan.FromSeconds(1), ActivitySettings.ScanInterval(settings));
    }

    [Fact]
    public void With_recording_off_the_page_says_so_instead_of_the_traffic_note()
    {
        var settings = new HelmSettings();
        settings.Collection.NetworkActivity = false;
        using var session = ActivityTestSupport.Session(new Helm.App.DesignData.DemoNetworkOptions(MeasuresTraffic: false),
            settings: settings);
        using var page = ActivityTestSupport.Page(session);

        Assert.True(page.IsRecordingOff);
        Assert.False(page.HasTrafficNote);
        Assert.StartsWith("Network activity is not recorded", ActivityPageViewModel.RecordingOffText, StringComparison.Ordinal);

        var on = session.Settings;
        on.Collection.NetworkActivity = true;
        session.ApplySettings(on);
        Assert.False(page.IsRecordingOff);
        Assert.True(page.HasTrafficNote);
    }

    [AvaloniaFact]
    public void Settings_collection_shows_the_network_activity_rows()
    {
        using var fixture = new ShellFixture();
        fixture.Click(fixture.Find<Button>("SettingsNavButton"));
        var page = Assert.IsType<SettingsPageViewModel>(fixture.ViewModel.CurrentPage);
        fixture.Click(fixture.All<Button>().Single(b => b.Classes.Contains("section") && (string?)b.Tag == "collection"));
        Assert.Equal("collection", page.SelectedSection.Key);

        var label = fixture.All<TextBlock>().First(t => t.Text == "Record network activity");
        var scroller = fixture.Find<ScrollViewer>("SectionScroller");
        var top = label.TranslatePoint(new Point(0, 0), scroller)!.Value.Y;
        scroller.Offset = new Vector(0, Math.Max(0, scroller.Offset.Y + top - 80));
        ShellFixture.Pump();

        Assert.True(label.IsEffectivelyVisible);
        Assert.Contains(fixture.All<TextBlock>(), static t => t.Text == "Scan interval");
        fixture.Save("Settings_collection_network_activity");
    }
}
