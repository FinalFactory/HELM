using Helm.App.Tests.Shell;
using Helm.App.ViewModels;
using Helm.App.ViewModels.Incidents;
using Helm.App.ViewModels.Pages;
using Helm.Core.Diagnosis;
using Helm.Core.Processes;

namespace Helm.App.Tests.Pages;

/// <summary>Spec section 12: the incident list, "That was slow just now", the toast, and markers that open incidents.</summary>
public sealed class IncidentsTests
{
    private sealed class NoTimer : IDisposable
    {
        public void Dispose()
        {
        }
    }

    private static MainViewModel Shell(RecordingSession session) =>
        new(session, TestData.Inline, new TestRestart().Restart, static (_, _) => new NoTimer(),
            background: TestData.Inline);

    [Fact]
    public void The_page_lists_incidents_newest_first_with_their_evidence()
    {
        using var session = new RecordingSession();
        using var page = new IncidentsPageViewModel(session, TestData.Inline);

        Assert.Equal("4 incidents", page.CountText);
        Assert.Equal(page.Items.Select(i => i.Time).OrderByDescending(t => t), page.Items.Select(i => i.Time));
        var hang = page.Items[0];
        Assert.Same(hang, page.Selected);
        Assert.True(hang.IsSelected);
        Assert.Equal(IncidentKind.Hang, hang.Incident.Kind);
        Assert.Equal("HANG", hang.KindText);
        Assert.True(hang.IsDetected);
        Assert.Equal("1.4 s", hang.DurationText);
        Assert.Equal("26 min ago", hang.AgoText);
        Assert.EndsWith(" · 26 min ago · lasted 1.4 s", hang.MetaText, StringComparison.Ordinal);
        Assert.True(hang.HasEvidence);
        Assert.True(hang.HasLimitations);
        Assert.True(hang.HasProcesses);
        Assert.Equal(1.0, hang.Processes.Max(p => p.CpuFraction), 6);

        var yesterday = page.Items[^1];
        Assert.Equal("MARKED", yesterday.KindText);
        Assert.False(yesterday.IsDetected);
        Assert.False(yesterday.HasDuration);
        Assert.False(yesterday.HasProcesses);
        Assert.Contains(' ', yesterday.TimeText); // "Oct 9 09:30:00": the date, since it was not today
    }

    [Fact]
    public void An_empty_session_explains_how_incidents_are_made()
    {
        using var fake = TestData.Session();
        using var session = new HistoryTestSession(fake);
        using var page = new IncidentsPageViewModel(session, TestData.Inline);

        Assert.True(page.IsEmpty);
        Assert.False(page.HasSelection);
        Assert.Contains("That was slow just now", page.EmptyText, StringComparison.Ordinal);
    }

    [Fact]
    public void A_recorded_incident_appears_and_the_selection_stays()
    {
        using var session = new RecordingSession();
        using var page = new IncidentsPageViewModel(session, TestData.Inline);
        page.SetActive(true);
        var second = page.Items[1];
        second.SelectCommand.Execute(null);

        var incident = session.MarkSlowNow()!;

        Assert.Equal(5, page.Items.Count);
        Assert.Equal(incident.Id, page.Items[0].Id);
        Assert.Equal(second.Id, page.Selected!.Id);
        page.Select(incident.Id);
        Assert.Equal(incident.Id, page.Selected!.Id);
        Assert.StartsWith("You marked this moment as slow", page.Selected.Summary, StringComparison.Ordinal);
    }

    [Fact]
    public void That_was_slow_records_shows_a_toast_and_Open_selects_it_on_the_Incidents_page()
    {
        using var session = new RecordingSession();
        using var shell = Shell(session);

        Assert.True(shell.Incidents.MarkSlowNowCommand.CanExecute(null));
        shell.Incidents.MarkSlowNowCommand.Execute(null);

        Assert.Equal(1, session.MarkSlowNowCount);
        Assert.False(shell.Incidents.IsMarking);
        var toast = shell.Incidents.Toast;
        Assert.True(toast.IsVisible);
        Assert.Equal("MARKED AS SLOW", toast.Heading);
        Assert.StartsWith("You marked this moment as slow", toast.Text, StringComparison.Ordinal);
        Assert.True(toast.CanOpen);

        toast.OpenCommand.Execute(null);

        Assert.False(toast.IsVisible);
        var page = Assert.IsType<IncidentsPageViewModel>(shell.CurrentPage);
        Assert.Equal(toast.IncidentId, page.Selected!.Id);
        Assert.True(shell.Groups.Single(g => g.Title == "ANALYZE").Items.Single(i => i.Key == "incidents").IsSelected);
    }

    [Fact]
    public void That_was_slow_on_a_collector_without_incidents_says_so()
    {
        using var session = new RecordingSession { SupportsIncidents = false };
        using var shell = Shell(session);

        shell.Incidents.MarkSlowNow();

        Assert.True(shell.Incidents.Toast.IsVisible);
        Assert.Equal("NOT RECORDED", shell.Incidents.Toast.Heading);
        Assert.False(shell.Incidents.Toast.CanOpen);
        Assert.Contains("does not record incidents", shell.Incidents.Toast.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void Incidents_recorded_elsewhere_toast_except_alerts_and_except_on_the_Incidents_page()
    {
        using var session = new RecordingSession();
        using var shell = Shell(session);
        var source = new ScriptedIncidents(session);

        source.Raise(IncidentKind.Alert);
        Assert.False(shell.Incidents.Toast.IsVisible);

        source.Raise(IncidentKind.Hang);
        Assert.True(shell.Incidents.Toast.IsVisible);
        Assert.Equal("INCIDENT RECORDED", shell.Incidents.Toast.Heading);
        shell.Incidents.Toast.DismissCommand.Execute(null);

        shell.Navigate("incidents");
        source.Raise(IncidentKind.Pressure);
        Assert.False(shell.Incidents.Toast.IsVisible);
    }

    [Fact]
    public void A_marker_on_the_Overview_opens_its_incident()
    {
        using var session = new RecordingSession();
        using var shell = Shell(session);
        var overview = Assert.IsType<OverviewViewModel>(shell.CurrentPage);
        Assert.Equal(session.Incidents.Count, overview.Markers.Count);
        var target = session.Incidents[2];

        overview.OpenIncidentCommand.Execute(target.Id);

        var page = Assert.IsType<IncidentsPageViewModel>(shell.CurrentPage);
        Assert.Equal(target.Id, page.Selected!.Id);
    }

    [Fact]
    public void Markers_follow_recorded_incidents_on_Overview_and_History()
    {
        using var session = new RecordingSession();
        using var shell = Shell(session);
        shell.Navigate("history");
        var history = Assert.IsType<HistoryPageViewModel>(shell.CurrentPage);
        var overview = GetOverview(shell);
        var before = history.Timeline.Markers.Count;

        var incident = session.MarkSlowNow()!;

        Assert.Equal(before + 1, history.Timeline.Markers.Count);
        Assert.Contains(history.Timeline.Markers, m => m.Id == incident.Id && m.Time == incident.Time);
        Assert.Contains(overview.Markers, m => m.Id == incident.Id);

        // A click on a History marker's head opens the incident too.
        history.Timeline.OpenMarker!(incident.Id);
        Assert.Equal(incident.Id, Assert.IsType<IncidentsPageViewModel>(shell.CurrentPage).Selected!.Id);
    }

    [Fact]
    public void Show_in_History_pins_the_incident_moment()
    {
        using var session = new RecordingSession();
        using var shell = Shell(session);
        shell.Navigate("incidents");
        var page = Assert.IsType<IncidentsPageViewModel>(shell.CurrentPage);
        var target = page.Items[1]; // 3 h ago: beyond the 1 h span, inside 24 h
        target.SelectCommand.Execute(null);
        shell.Navigate("history");
        ((HistoryPageViewModel)shell.CurrentPage!).SetSpanCommand.Execute(HistorySpan.Hour);
        shell.Navigate("incidents");

        page.ShowInHistoryCommand.Execute(null);

        var history = Assert.IsType<HistoryPageViewModel>(shell.CurrentPage);
        Assert.Equal(target.Time, history.Timeline.Marks.PinA);
        Assert.Equal(HistorySpan.Day, history.Span);
        Assert.NotNull(history.PinA);
    }

    private static OverviewViewModel GetOverview(MainViewModel shell)
    {
        var current = shell.CurrentPage;
        shell.Navigate("overview");
        var overview = (OverviewViewModel)shell.CurrentPage!;
        shell.Navigate(current!.Key);
        return overview;
    }

    /// <summary>Raises incidents of any kind through the session's event (as hang detection or alerts would).</summary>
    private sealed class ScriptedIncidents(RecordingSession session)
    {
        public void Raise(IncidentKind kind)
        {
            var incident = new Incident(Guid.NewGuid(), session.Latest.Time, kind, TimeSpan.FromSeconds(2),
                kind + " happened.", [], [], Array.Empty<ProcessHistoryEntry>());
            session.RaiseIncident(incident);
        }
    }
}
