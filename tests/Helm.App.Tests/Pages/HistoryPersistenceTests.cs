using Avalonia.Headless.XUnit;
using Helm.App.Tests.Shell;
using Helm.App.ViewModels.Pages;
using Helm.Core.Sensors;

namespace Helm.App.Tests.Pages;

/// <summary>The History page keeps its sensors, span and axis in the display settings (item 20).</summary>
public sealed class HistoryPersistenceTests
{
    private static HistoryPageViewModel Open(RecordingSession session)
    {
        var page = new HistoryPageViewModel(session, TestData.Inline);
        page.SetActive(true);
        return page;
    }

    [AvaloniaFact]
    public void Defaults_are_not_written_until_the_user_changes_something()
    {
        using var session = new RecordingSession();
        using var page = Open(session);

        Assert.Equal(5, page.Graphs.Count);
        Assert.Empty(session.SettingsCalls);
        Assert.Equal(HistorySpan.Day, page.Span);
        Assert.True(page.IsLogarithmic);
    }

    [AvaloniaFact]
    public void Span_and_axis_are_saved_but_the_default_graph_list_stays_empty()
    {
        using var session = new RecordingSession();
        using var page = Open(session);

        page.SetSpanCommand.Execute(HistorySpan.Hour);
        page.SetLinearCommand.Execute(null);

        var display = session.Settings.Display;
        Assert.Equal("1h", display.HistorySpan);
        Assert.False(display.HistoryLogarithmic);
        Assert.Empty(display.HistorySensors);
        Assert.Equal(5, page.Graphs.Count); // its own save did not rebuild or change the graphs
    }

    [AvaloniaFact]
    public void Chosen_graphs_are_saved_in_order_and_restored_by_a_new_page()
    {
        using var session = new RecordingSession();
        var catalog = session.Latest.Catalog;
        var memory = catalog.FindFirst(SensorRole.MemoryUsed)!.Id;
        var temperature = catalog.FindFirst(SensorRole.CpuPackageTemperature)!.Id;
        List<string> expected;
        using (var page = Open(session))
        {
            page.Graphs[0].RemoveCommand.Execute(null); // CPU
            page.Toggle(temperature);
            expected = [.. page.Graphs.Select(static g => g.Sensor.Value)];
            Assert.Equal(expected, session.Settings.Display.HistorySensors);
            Assert.Equal(memory, page.Graphs[0].Sensor);
            page.SetSpanCommand.Execute(HistorySpan.Max);
        }

        using var restored = Open(session);
        Assert.Equal(expected, restored.Graphs.Select(static g => g.Sensor.Value));
        Assert.Equal(HistorySpan.Max, restored.Span);
    }

    [AvaloniaFact]
    public void Saved_sensors_that_do_not_exist_yet_are_kept_and_shown_once_they_appear()
    {
        using var session = new RecordingSession();
        var memory = session.Latest.Catalog.FindFirst(SensorRole.MemoryUsed)!.Id.Value;
        session.EditFile(s =>
        {
            s.Display.HistorySensors = ["cpu/utilization-that-comes-later", memory];
            s.Display.HistoryLogarithmic = false;
        });
        using var page = Open(session);

        Assert.False(page.IsLogarithmic);
        var only = Assert.Single(page.Graphs);
        Assert.Equal(memory, only.Sensor.Value);

        // Another change saves the missing sensor along with the shown one.
        page.SetSpanCommand.Execute(HistorySpan.Hour);
        Assert.Equal([memory, "cpu/utilization-that-comes-later"], session.Settings.Display.HistorySensors);
    }

    [AvaloniaFact]
    public void A_hand_edited_file_changes_the_page()
    {
        using var session = new RecordingSession();
        using var page = Open(session);
        var memory = session.Latest.Catalog.FindFirst(SensorRole.MemoryUsed)!.Id.Value;

        session.EditFile(s =>
        {
            s.Display.HistorySensors = [memory];
            s.Display.HistorySpan = "max";
            s.Display.HistoryLogarithmic = false;
        });

        Assert.Equal([memory], page.Graphs.Select(static g => g.Sensor.Value));
        Assert.Equal(HistorySpan.Max, page.Span);
        Assert.False(page.IsLogarithmic);

        // Emptied again: back to the page defaults.
        session.EditFile(static s => s.Display.HistorySensors = []);
        Assert.Equal(5, page.Graphs.Count);
    }

    [AvaloniaFact]
    public void An_unknown_span_in_the_file_is_the_default()
    {
        Assert.Equal(HistorySpan.Day, HistoryPageViewModel.ParseSpan("week"));
        Assert.Equal(HistorySpan.Day, HistoryPageViewModel.ParseSpan(null));
        Assert.Equal(HistorySpan.Max, HistoryPageViewModel.ParseSpan(" MAX "));
        Assert.Equal("1h", HistoryPageViewModel.SpanKey(HistorySpan.Hour));
    }
}
