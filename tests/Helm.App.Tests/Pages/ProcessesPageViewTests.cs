using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Helm.App.Graphs;
using Helm.App.ViewModels;
using Helm.App.ViewModels.Pages;
using Helm.App.Views;
using Helm.App.Views.Processes;
using Helm.Core.Processes;
using Helm.Runtime.Settings;

namespace Helm.App.Tests.Pages;

/// <summary>The Processes page in the real window, driven by input; every test saves a screenshot.</summary>
public sealed class ProcessesPageViewTests
{
    private static PageWindow Open(PageFakeOptions? options = null, ProcessSnapshot? snapshot = null)
    {
        var session = new PageFakeSession(options);
        session.Publish(snapshot ?? ProcessesDemoList.Create(ProcessFixtures.Time));
        return new PageWindow(session, "processes");
    }

    private static HelmSettings Columns(params string[] keys)
    {
        var settings = new HelmSettings();
        settings.Display.ProcessColumns = [.. keys];
        return settings;
    }

    [AvaloniaFact]
    public void Processes_grouped_with_an_expanded_application()
    {
        using var window = Open();
        var page = window.Page<ProcessesPageViewModel>();
        Assert.True(window.Session.ProcessesVisible);
        Assert.Equal(ProcessListMode.Grouped, page.Table.Mode);
        Assert.Contains("active", window.Find<Button>("GroupedButton").Classes);

        // Expand Firefox by clicking its chevron.
        var list = window.Find<ListBox>("RowList");
        var firefox = list.GetRealizedContainers().OfType<ListBoxItem>()
            .Single(c => c.DataContext is ProcessRowViewModel { Name: "Firefox", IsGroup: true });
        var chevron = firefox.GetVisualDescendantsOfType<Button>().Single(b => b.Classes.Contains("expander"));
        window.Click(chevron);

        Assert.True(page.Table.Rows.Single(r => r.Name == "Firefox" && r.IsGroup).IsExpanded);
        Assert.Equal(12, page.Table.Rows.Count(r => r.Name == "Firefox" && !r.IsGroup));
        Assert.True(window.Fits(window.Find<ProcessTable>("ProcessList")));
        Assert.False(window.Find<Border>("DetailsDrawer").IsVisible);

        // Virtualised: far fewer containers than rows.
        Assert.InRange(list.GetRealizedContainers().Count(), 1, 40);
        Screenshots.Save(window.Window);
    }

    [AvaloniaFact]
    public void Processes_tree_with_many_columns()
    {
        using var window = Open(new PageFakeOptions
        {
            Settings = Columns("name", "pid", "cpu", "memory", "working-set", "threads", "handles", "io-read",
                "io-write", "user", "path"),
        }, ProcessFixtures.Snapshot());
        window.Click(window.Find<Button>("TreeButton"));
        var page = window.Page<ProcessesPageViewModel>();
        Assert.Equal(ProcessListMode.Tree, page.Table.Mode);

        // Every header is laid out inside the panel and in settings order.
        var headers = window.Find<ProcessColumnsPanel>("HeaderColumns");
        var visible = headers.Children.Where(c => c.IsVisible).OrderBy(c => c.Bounds.X).ToList();
        Assert.Equal(11, visible.Count);
        Assert.Equal(page.Table.Layout.Columns, visible.Select(ProcessColumnsPanel.GetColumn));
        Assert.Equal(ProcessColumn.Path, page.Table.Layout.Columns[^1]);
        Assert.True(window.Fits(visible[^1]), $"Last header ends at {visible[^1].Bounds.Right}");

        // Header click sorts.
        window.Click(window.Find<Button>("ThreadsHeader"));
        Assert.Equal(ProcessColumn.Threads, page.Table.SortColumn);
        Assert.Contains("sorted", window.Find<Button>("ThreadsHeader").Classes);
        Screenshots.Save(window.Window);
    }

    [AvaloniaFact]
    public void Processes_details_drawer_open()
    {
        var history = new ProcessesFakeHistory(ProcessFixtures.Time, "/usr/share/dotnet/dotnet");
        using var window = Open(new PageFakeOptions
        {
            ProcessControl = new ProcessesFakeControl(),
            ProcessHistory = history,
        }, ProcessFixtures.Snapshot());
        var page = window.Page<ProcessesPageViewModel>();

        Assert.True(page.ShowProcess(1500));
        PageWindow.Pump();

        var drawer = window.Find<Border>("DetailsDrawer");
        Assert.True(drawer.IsVisible);
        Assert.True(window.Fits(drawer));
        Assert.Equal("1500", window.Find<TextBlock>("DetailsPidText").Text);
        Assert.True(window.Find<StackPanel>("ActionsPanel").IsVisible);
        Assert.False(window.Find<TextBlock>("NoHistoryText").IsVisible);
        var cpu = window.Find<TimeGraph>("DetailsCpuGraph");
        Assert.True(cpu.Bounds.Width > 250, $"Drawer CPU graph is {cpu.Bounds.Width} px wide");
        Assert.True(double.IsFinite(cpu.Columns.Peak) && cpu.Columns.Peak > 0);
        Assert.Equal(1500, window.Find<ListBox>("RowList").SelectedItem is ProcessRowViewModel row ? row.ProcessId : 0);
        Screenshots.Save(window.Window);
    }

    [AvaloniaFact]
    public void Processes_end_confirmation_then_failure_message()
    {
        var control = new ProcessesFakeControl { Succeeds = false, Failure = "Access is denied." };
        using var window = Open(new PageFakeOptions { ProcessControl = control }, ProcessFixtures.Snapshot());
        var page = window.Page<ProcessesPageViewModel>();
        page.ShowProcess(1);
        PageWindow.Pump();

        window.Click(window.Find<Button>("EndProcessButton"));
        Assert.True(window.Find<Border>("ConfirmPanel").IsVisible);
        Assert.Empty(control.Terminated);
        Screenshots.Save(window.Window, "Processes_end_confirmation");

        window.Click(window.Find<Button>("ConfirmButton"));
        Assert.Single(control.Terminated);
        var message = window.Find<TextBlock>("ActionMessageText");
        Assert.True(message.IsVisible);
        Assert.Equal("Access is denied.", message.Text);
        Assert.Contains("failed", message.Classes);
        Assert.False(window.Find<Border>("ConfirmPanel").IsVisible);
        Screenshots.Save(window.Window, "Processes_end_failed");
    }

    [AvaloniaFact]
    public void Processes_without_control_or_history_hide_actions_and_explain()
    {
        using var window = Open(snapshot: ProcessFixtures.Snapshot(
            ProcessFixtures.AllFields & ~(ProcessFields.IoBytes | ProcessFields.HandleCount)));
        var page = window.Page<ProcessesPageViewModel>();
        page.ShowProcess(1300);
        PageWindow.Pump();

        Assert.False(window.Find<StackPanel>("ActionsPanel").IsVisible);
        Assert.True(window.Find<TextBlock>("NoHistoryText").IsVisible);
        Assert.Equal("—", page.Details.HandlesText);
        Screenshots.Save(window.Window);
    }

    [AvaloniaFact]
    public void Typing_in_the_filter_narrows_the_list()
    {
        using var window = Open();
        var page = window.Page<ProcessesPageViewModel>();
        window.Click(window.Find<TextBox>("ProcessFilterBox"));
        window.Window.KeyTextInput("/usr/bin/fire");
        PageWindow.Pump();

        Assert.Equal(["Firefox"], page.Table.Rows.Select(r => r.Name));
        Assert.Equal("415", window.Find<TextBlock>("PageCountText").Text);
        Screenshots.Save(window.Window);
    }

    [AvaloniaFact]
    public void Column_chooser_shows_a_column()
    {
        using var window = Open();
        var page = window.Page<ProcessesPageViewModel>();
        window.Click(window.Find<Button>("ColumnsButton"));
        PageWindow.Pump();

        var boxes = window.Window.GetVisualDescendantsOfType<CheckBox>().ToList();
        if (boxes.Count == 0)
        {
            // The flyout lives in an overlay layer of the top level.
            boxes = Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(
                    Avalonia.Controls.Primitives.OverlayLayer.GetOverlayLayer(window.Window)!)
                .OfType<CheckBox>().ToList();
        }

        Assert.Equal(ProcessColumns.Count - 1, boxes.Count); // every column but the name, in five sections
        Screenshots.Save(window.Window, "Processes_column_chooser");
        window.Click(boxes.Single(b => (string?)b.Content == "Working set"));

        Assert.Contains(ProcessColumn.WorkingSet, page.Table.Layout.Columns);
        Assert.Contains("working-set", window.Session.Settings.Display.ProcessColumns);
    }
}

public sealed class ProcessesPagePerformanceTests
{
    [AvaloniaFact]
    public void Process_sample_costs_little_on_the_ui_thread()
    {
        using var window = new PageWindow(new PageFakeSession(), "processes");
        var session = window.Session;
        var page = window.Page<ProcessesPageViewModel>();
        var columns = session.Settings;
        columns.Display.ProcessColumns = [.. ProcessColumns.All.Select(ProcessColumns.Key)];
        session.ApplySettings(columns);
        session.Publish(ProcessesDemoList.Create(ProcessFixtures.Time));
        PageWindow.Pump();

        const int Runs = 20;
        var watch = new System.Diagnostics.Stopwatch();
        var update = new System.Diagnostics.Stopwatch();
        for (var i = 0; i < Runs; i++)
        {
            var snapshot = ProcessesDemoList.Create(ProcessFixtures.Time.AddSeconds(2 * (i + 1)));
            watch.Start();
            update.Start();
            page.Table.Update(snapshot);
            update.Stop();
            PageWindow.Pump();
            watch.Stop();
        }

        var perSample = watch.Elapsed.TotalMilliseconds / Runs;

        // The same rebuild without a view attached: the view-model's own share.
        var detached = new ProcessTableViewModel { AllowExpand = true, Layout = page.Table.Layout };
        var snapshots = Enumerable.Range(0, Runs)
            .Select(i => ProcessesDemoList.Create(ProcessFixtures.Time.AddSeconds(2 * i)))
            .ToArray();
        detached.Update(snapshots[0]);
        var alone = System.Diagnostics.Stopwatch.StartNew();
        foreach (var snapshot in snapshots)
        {
            detached.Update(snapshot);
        }

        alone.Stop();
        TestContext.Current.TestOutputHelper?.WriteLine(
            $"  table rebuild without a view: {alone.Elapsed.TotalMilliseconds / Runs:F2} ms");
        TestContext.Current.TestOutputHelper?.WriteLine(
            $"Processes page, {page.Table.Snapshot.Processes.Count} processes, 11 columns: " +
            $"{perSample:F2} ms per sample (update + layout + headless Skia render), of which the table rebuild " +
            $"{update.Elapsed.TotalMilliseconds / Runs:F2} ms");
        Assert.True(perSample < 250, $"one process sample took {perSample:F2} ms");
    }
}

internal static class VisualTestExtensions
{
    public static IEnumerable<T> GetVisualDescendantsOfType<T>(this Avalonia.Visual visual)
        where T : Avalonia.Visual =>
        Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(visual).OfType<T>();
}
