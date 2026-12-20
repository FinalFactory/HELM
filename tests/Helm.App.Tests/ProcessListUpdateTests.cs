using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Helm.App.DesignData;
using Helm.App.ViewModels;
using Helm.App.Views;
using Helm.App.Views.Processes;

namespace Helm.App.Tests;

/// <summary>
/// A new process list must not rebuild the list's controls (that cost ~8 MB of allocation and most of the UI thread's
/// time per update), yet every visible row must show the new values. And a hidden Overview does no work.
/// </summary>
public sealed class ProcessListUpdateTests
{
    [AvaloniaFact]
    public void A_process_update_keeps_the_row_controls_and_shows_the_new_values()
    {
        var time = new ManualTimeProvider(TestData.Start);
        using var session = TestData.Session(time);
        using var main = new MainViewModel(session);
        var window = new MainWindow(main) { Width = 1440, Height = 900 };
        window.Show();
        Tick(session, time, 4);
        var list = window.GetVisualDescendants().OfType<ListBox>().Single(l => l.Name == "RowList");
        var before = list.GetVisualDescendants().OfType<TextBlock>().ToList();

        // Synthetic processes change CPU, order and the "new" dots with every process list.
        Tick(session, time, 6);

        var after = list.GetVisualDescendants().OfType<TextBlock>().ToList();
        Assert.Equal(before.Count, after.Count);
        Assert.All(after, text => Assert.Contains(text, before));

        var containers = list.GetRealizedContainers().OfType<ListBoxItem>().ToList();
        Assert.NotEmpty(containers);
        foreach (var container in containers)
        {
            var row = Assert.IsType<ProcessRowViewModel>(container.DataContext);
            var texts = container.GetVisualDescendants().OfType<TextBlock>().Select(Text).ToList();
            Assert.Contains(texts, t => t.StartsWith(row.Name, StringComparison.Ordinal));

            // The other cells are drawn by the row panel: what it drew is the row's current text.
            var cells = container.GetVisualDescendants().OfType<ProcessRowPanel>().Single();
            Assert.Same(row, cells.Row);
            Assert.Equal([ProcessColumn.Pid, ProcessColumn.Cpu, ProcessColumn.Memory], cells.DrawnColumns);
            foreach (var column in cells.DrawnColumns)
            {
                Assert.Equal(row.CellText(column), cells.CellText(column));
            }
        }

        window.Close();
    }

    [AvaloniaFact]
    public void A_hidden_overview_skips_samples_and_catches_up_when_shown()
    {
        var time = new ManualTimeProvider(TestData.Start);
        using var session = TestData.Session(time);
        using var main = new MainViewModel(session);
        var overview = (OverviewViewModel)main.CurrentPage!;
        Tick(session, time, 2);
        var updates = overview.UpdateCount;

        main.Navigate("processes");
        Tick(session, time, 5);
        Assert.Equal(updates, overview.UpdateCount);
        Assert.NotEqual(session.Latest.Time, overview.Now);

        main.Navigate("overview");
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(session.Latest.Time, overview.Now);
        Assert.Equal(session.Processes.Processes.Count.ToString(System.Globalization.CultureInfo.InvariantCulture),
            overview.Processes.ProcessCountText.Replace(",", "", StringComparison.Ordinal));
        Assert.True(session.ProcessesVisible);
    }

    private static string Text(TextBlock block) =>
        block.Inlines is { Count: > 0 } inlines
            ? string.Concat(inlines.OfType<Run>().Select(r => r.Text))
            : block.Text ?? "";

    private static void Tick(FakeSession session, ManualTimeProvider time, int samples)
    {
        for (var i = 0; i < samples; i++)
        {
            time.Advance(TimeSpan.FromSeconds(1));
            session.Tick();
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Dispatcher.UIThread.RunJobs();
        }
    }
}
