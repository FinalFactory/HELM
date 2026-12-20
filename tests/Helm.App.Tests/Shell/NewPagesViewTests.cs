using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using Helm.App.Graphs;
using Helm.App.ViewModels;
using Helm.App.ViewModels.Pages;
using Helm.Core.Sensors;
using Helm.Runtime;
using Helm.Runtime.Settings;

namespace Helm.App.Tests.Shell;

/// <summary>The new pages and shell parts in the real window, with screenshots for review.</summary>
public sealed class NewPagesViewTests
{
    [AvaloniaFact]
    public void Services_page_lists_services_and_stops_one_after_confirmation()
    {
        using var fixture = new ShellFixture();
        fixture.ViewModel.Navigate("services");
        ShellFixture.Pump();
        var page = Assert.IsType<ServicesPageViewModel>(fixture.ViewModel.CurrentPage);
        var list = fixture.Find<ListBox>("ServiceList");
        Assert.True(list.IsEffectivelyVisible);
        Assert.Equal(page.Rows.Count, list.ItemCount);
        Assert.False(fixture.Find<Border>("ServiceDetails").IsVisible);
        Assert.Matches(@"^\d+ services · \d+ running$", fixture.Find<TextBlock>("ListCountText").Text!);

        page.SelectedRow = page.Rows.First(r => r.IsRunning && r.Name is not ("MpsSvc" or "firewalld.service"));
        ShellFixture.Pump();
        Assert.True(fixture.Find<Border>("ServiceDetails").IsEffectivelyVisible);
        fixture.Click(fixture.Find<Button>("StopServiceButton"));
        Assert.True(fixture.Find<Border>("ServiceConfirmPanel").IsEffectivelyVisible);
        fixture.Save("Services_confirm_stop");

        fixture.Click(fixture.Find<Button>("ServiceConfirmButton"));
        Assert.False(fixture.Find<Border>("ServiceConfirmPanel").IsVisible);
        Assert.StartsWith("Stopped ", fixture.Find<TextBlock>("ServiceActionMessage").Text, StringComparison.Ordinal);
        fixture.Save("Services_page");
    }

    [AvaloniaFact]
    public void Services_page_shows_a_refusal_in_the_critical_colour()
    {
        using var fixture = new ShellFixture();
        fixture.ViewModel.Navigate("services");
        ShellFixture.Pump();
        var page = (ServicesPageViewModel)fixture.ViewModel.CurrentPage!;
        page.SelectedRow = page.Rows.Single(r => r.Name is "MpsSvc" or "firewalld.service");
        ShellFixture.Pump();
        fixture.Click(fixture.Find<Button>("StopServiceButton"));
        fixture.Click(fixture.Find<Button>("ServiceConfirmButton"));

        var message = fixture.Find<TextBlock>("ServiceActionMessage");
        Assert.Contains("failed", message.Classes);
        Assert.StartsWith("Access is denied.", message.Text, StringComparison.Ordinal);
        fixture.Save("Services_refused");
    }

    [AvaloniaFact]
    public void Startup_page_lists_programs_and_shows_the_selected_command()
    {
        using var fixture = new ShellFixture();
        fixture.ViewModel.Navigate("startup");
        ShellFixture.Pump();
        var page = Assert.IsType<StartupPageViewModel>(fixture.ViewModel.CurrentPage);
        Assert.Equal(page.Rows.Count, fixture.Find<ListBox>("StartupList").ItemCount);
        page.SelectedRow = page.Rows[0];
        ShellFixture.Pump();

        Assert.True(fixture.Find<Border>("StartupDetails").IsEffectivelyVisible);
        Assert.Equal(page.Rows[0].Command, fixture.Find<SelectableTextBlock>("StartupCommandText").Text);
        fixture.Save("Startup_page");
    }

    [AvaloniaFact]
    public void Users_page_lists_sessions_and_sorts_by_a_header()
    {
        using var fixture = new ShellFixture();
        fixture.ViewModel.Navigate("users");
        ShellFixture.Pump();
        var page = Assert.IsType<UsersPageViewModel>(fixture.ViewModel.CurrentPage);
        Assert.Equal(page.Rows.Count, fixture.Find<ListBox>("UserList").ItemCount);

        fixture.Click(fixture.Find<Button>("UserHeader"));
        Assert.Equal("USER ↓", page.UserColumn.Text);
        fixture.Save("Users_page");
    }

    [AvaloniaFact]
    public void An_unsupported_list_shows_its_explanation_instead_of_a_table()
    {
        using var fake = TestData.Session();
        using var session = new Pages.HistoryTestSession(fake);
        using var viewModel = new MainViewModel(session, null, new TestRestart().Restart, background: TestData.Inline);
        var window = new Views.MainWindow(viewModel) { Width = 1440, Height = 900 };
        window.Show();
        viewModel.Navigate("services");
        ShellFixture.Pump();

        var message = window.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Name == "ListMessage");
        Assert.True(message.IsEffectivelyVisible);
        Assert.Contains("cannot be listed here", message.Text, StringComparison.Ordinal);
        Assert.False(window.GetVisualDescendants().OfType<ListBox>().Single(l => l.Name == "ServiceList").IsVisible);
        Screenshots.Save(window, "Services_unsupported");
        window.Close();
    }

    [AvaloniaFact]
    public void Incidents_page_shows_the_list_and_the_selected_incident()
    {
        using var fixture = new ShellFixture();
        fixture.ViewModel.Navigate("incidents");
        ShellFixture.Pump();
        var page = Assert.IsType<IncidentsPageViewModel>(fixture.ViewModel.CurrentPage);

        Assert.Equal(page.Items.Count, fixture.Find<ItemsControl>("IncidentList").ItemCount);
        Assert.Equal(page.Items[0].Summary, fixture.Find<TextBlock>("IncidentSummaryText").Text);
        Assert.True(fixture.Find<ItemsControl>("EvidenceList").ItemCount > 0);
        Assert.True(fixture.Find<ItemsControl>("IncidentProcesses").ItemCount > 0);
        fixture.Save("Incidents_page");

        // The oldest one: from yesterday, nothing stood out, no applications known.
        page.Select(page.Items[^1].Id);
        ShellFixture.Pump();
        Assert.Equal(page.Items[^1].Summary, fixture.Find<TextBlock>("IncidentSummaryText").Text);
        fixture.Save("Incidents_page_old");
    }

    [AvaloniaFact]
    public void The_title_bar_button_marks_a_slow_moment_and_the_toast_opens_it()
    {
        using var fixture = new ShellFixture();
        var button = fixture.Find<Button>("SlowButton");
        var bounds = button.TranslatePoint(new Point(button.Bounds.Width, button.Bounds.Height), fixture.Window)!.Value;
        Assert.True(bounds.Y <= 44, "the button sits in the title bar");

        fixture.Click(button);

        Assert.Equal(1, fixture.Session.MarkSlowNowCount);
        Assert.True(fixture.Find<Panel>("IncidentToastHost").IsEffectivelyVisible);
        Assert.Equal("MARKED AS SLOW", fixture.Find<TextBlock>("IncidentToastHeading").Text);
        fixture.Save("Incident_toast");

        fixture.Click(fixture.Find<Button>("OpenIncidentButton"));
        var page = Assert.IsType<IncidentsPageViewModel>(fixture.ViewModel.CurrentPage);
        Assert.Equal(fixture.Session.Incidents[0].Id, page.Selected!.Id);
        Assert.False(fixture.Find<Panel>("IncidentToastHost").IsVisible);
    }

    [AvaloniaFact]
    public void Overview_graphs_mark_incidents_and_a_click_on_a_marker_opens_it()
    {
        using var fixture = new ShellFixture();
        // A recent incident, so its marker sits well inside the graph.
        fixture.Advance(60);
        var incident = fixture.Session.MarkSlowNow()!;
        fixture.Advance(30);
        var overview = (OverviewViewModel)fixture.ViewModel.CurrentPage!;
        Assert.Contains(overview.Markers, m => m.Id == incident.Id);
        fixture.ViewModel.Incidents.Toast.DismissCommand.Execute(null);
        ShellFixture.Pump();

        var graph = fixture.Find<TimeGraph>("CpuGraph");
        Assert.Equal(overview.Markers.Count, graph.Markers!.Count);
        fixture.Save("Overview_incident_markers");

        var plot = graph.PlotRect;
        var x = plot.Left + GraphMarkers.XOf(new GraphMarker(incident.Time, incident.Id), graph.Axis, graph.Now)!.Value *
            plot.Width;
        var head = graph.TranslatePoint(new Point(x, plot.Top + 3), fixture.Window)!.Value;
        fixture.Window.MouseMove(head);
        fixture.Window.MouseDown(head, MouseButton.Left);
        fixture.Window.MouseUp(head, MouseButton.Left);
        ShellFixture.Pump();

        var page = Assert.IsType<IncidentsPageViewModel>(fixture.ViewModel.CurrentPage);
        Assert.Equal(incident.Id, page.Selected!.Id);
    }

    [AvaloniaFact]
    public void History_graphs_mark_incidents_and_a_marker_head_opens_it_instead_of_pinning()
    {
        using var fixture = new ShellFixture();
        fixture.Advance(60);
        var incident = fixture.Session.MarkSlowNow()!;
        fixture.Advance(30);
        fixture.ViewModel.Incidents.Toast.DismissCommand.Execute(null);
        fixture.ViewModel.Navigate("history");
        ShellFixture.Pump();
        var history = (HistoryPageViewModel)fixture.ViewModel.CurrentPage!;
        fixture.Save("History_incident_markers");

        var overlay = fixture.All<Views.History.HistoryOverlay>().First();
        var timeline = history.Timeline;
        var x = GraphMarkers.XOf(new GraphMarker(incident.Time, incident.Id), timeline.Axis, timeline.Now)!.Value *
            overlay.Bounds.Width;
        var head = overlay.TranslatePoint(new Point(x, 3), fixture.Window)!.Value;
        fixture.Window.MouseMove(head);
        fixture.Window.MouseDown(head, MouseButton.Left);
        fixture.Window.MouseUp(head, MouseButton.Left);
        ShellFixture.Pump();

        Assert.Null(timeline.Marks.PinA);
        Assert.Equal(incident.Id, Assert.IsType<IncidentsPageViewModel>(fixture.ViewModel.CurrentPage).Selected!.Id);
    }

    [AvaloniaFact]
    public void A_critical_alert_colours_the_indicator_and_the_toast_red()
    {
        var settings = new HelmSettings();
        settings.Alerts.Rules.Add(new AlertRule
        {
            Id = "hot", Name = "GPU hot", Sensor = "role:GpuTemperature", Threshold = 85, Severity = AlertSeverity.Critical,
        });
        using var fixture = new ShellFixture(settings);
        var gpu = fixture.Session.Latest.Catalog.FindFirst(SensorRole.GpuTemperature)!;

        fixture.Session.RaiseAlert(new AlertEvent("hot", "GPU hot", gpu.Id, 86, TestData.Start, null, AlertSeverity.Critical));
        fixture.Advance(1);

        Assert.Contains("crit", fixture.Find<TextBlock>("AlertsIndicatorText").Classes);
        Assert.Contains("crit", fixture.Find<Ellipse>("AlertsIndicatorDot").Classes);
        Assert.Contains("crit", fixture.Find<Rectangle>("SeverityBar").Classes);
        Assert.Equal("CRITICAL", fixture.Find<TextBlock>("ToastLabel").Text);
        fixture.Save("Alert_toast_critical");
    }

    [AvaloniaFact]
    public void The_rule_editor_offers_the_severity()
    {
        using var fixture = new ShellFixture();
        fixture.ViewModel.OpenSettings();
        var settings = (SettingsPageViewModel)fixture.ViewModel.CurrentPage!;
        settings.SelectSection("alerts");
        settings.Alerts.Rules.AddCommand.Execute(null);
        ShellFixture.Pump();

        var choices = fixture.Find<ItemsControl>("SeverityChoices");
        Assert.Equal(2, choices.ItemCount);
        Assert.True(choices.IsEffectivelyVisible);
        fixture.Save("Settings_rule_severity");
    }

    [AvaloniaFact]
    public void The_status_bar_explains_an_in_process_fallback()
    {
        using var session = new RecordingSession();
        using var viewModel = new MainViewModel(session, null, new TestRestart().Restart, null, "service not running",
            TestData.Inline);
        var window = new Views.MainWindow(viewModel) { Width = 1440, Height = 900 };
        window.Show();
        ShellFixture.Pump();

        var text = window.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Name == "CollectorText");
        Assert.Equal("collector: in-process · not elevated · service not running", text.Text);
        Assert.Contains("warn", text.Classes);
        Assert.Equal("Sampling inside the app: service not running", ToolTip.GetTip(text));
        window.Close();
    }
}
