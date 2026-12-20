using Avalonia.Input;
using Helm.App.ViewModels;
using Helm.App.ViewModels.Pages;
using Helm.App.ViewModels.Palette;

namespace Helm.App.Tests.Shell;

public sealed class CommandPaletteTests
{
    private sealed class NoTimer : IDisposable
    {
        public void Dispose()
        {
        }
    }

    private static (RecordingSession Session, MainViewModel Shell, TestRestart Restart) Create()
    {
        var session = new RecordingSession();
        var restart = new TestRestart();
        var shell = new MainViewModel(session, TestData.Inline, restart.Restart, static (_, _) => new NoTimer());
        return (session, shell, restart);
    }

    [Theory]
    [InlineData("Processes", "processes", 0)]
    [InlineData("Processes", "proc", 1)]
    [InlineData("Sample now", "now", 2)]
    [InlineData("kwin_wayland", "wayland", 2)]
    [InlineData("Xwayland", "wayland", 3)]
    [InlineData("Overview", "VIEW", 3)]
    [InlineData("Overview", "xyz", -1)]
    [InlineData("Overview", "", 3)]
    public void Matching_is_case_insensitive_and_ranks_exact_prefix_word_substring(string text, string query, int score) =>
        Assert.Equal(score, CommandPaletteViewModel.Score(text, query));

    [Fact]
    public void An_empty_query_lists_pages_and_actions_but_no_processes()
    {
        var (session, shell, _) = Create();
        using var _session = session;
        using var _shell = shell;

        shell.Palette.Open();

        Assert.True(shell.Palette.IsOpen);
        // 14 pages (13 views and Settings) and 7 actions.
        Assert.Equal(14 + 7, shell.Palette.Results.Count);
        Assert.Contains(shell.Palette.Results, r => r.Kind == PaletteItemKind.Page && r.Title == "Network activity");
        Assert.Contains(shell.Palette.Results, r => r.Kind == PaletteItemKind.Action && r.Title == "Show open connections");
        Assert.Contains(shell.Palette.Results, r => r.Kind == PaletteItemKind.Action && r.Title == "Show firewall");
        Assert.DoesNotContain(shell.Palette.Results, r => r.Kind == PaletteItemKind.Process);
        Assert.Equal("Overview", shell.Palette.SelectedItem?.Title);
    }

    [Fact]
    public void Typing_finds_a_page_first_and_Enter_navigates()
    {
        var (session, shell, _) = Create();
        using var _session = session;
        using var _shell = shell;

        shell.Palette.Query = "stor";

        Assert.True(shell.Palette.IsOpen);
        Assert.Equal("Storage", shell.Palette.Results[0].Title);
        Assert.True(shell.Palette.HandleKey(Key.Enter));

        Assert.Equal("storage", shell.CurrentPage?.Key);
        Assert.False(shell.Palette.IsOpen);
        Assert.Equal("", shell.Palette.Query);
    }

    [Fact]
    public void Processes_are_found_by_name_and_by_pid()
    {
        var (session, shell, _) = Create();
        using var _session = session;
        using var _shell = shell;

        shell.Palette.Query = "fire";
        var firefox = Assert.Single(shell.Palette.Results, r => r.Kind == PaletteItemKind.Process);
        Assert.Equal("Firefox", firefox.Title);
        Assert.StartsWith("PID ", firefox.Detail, StringComparison.Ordinal);
        Assert.EndsWith(" · ×12", firefox.Detail, StringComparison.Ordinal); // one row for the application

        shell.Palette.Query = "s";
        Assert.True(shell.Palette.Results.Count(r => r.Kind == PaletteItemKind.Process) <= CommandPaletteViewModel.MaxProcesses);

        shell.Palette.Query = "27416";
        var unity = shell.Palette.Results[0];
        Assert.Equal(PaletteItemKind.Process, unity.Kind);
        Assert.Equal("Unity Editor", unity.Title);
        Assert.StartsWith("PID 27416 · ", unity.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public void Choosing_a_process_opens_it_on_the_Processes_page()
    {
        var (session, shell, _) = Create();
        using var _session = session;
        using var _shell = shell;
        shell.Palette.Query = "27416";

        shell.Palette.ExecuteSelected();

        var processes = Assert.IsType<ProcessesPageViewModel>(shell.CurrentPage);
        Assert.True(processes.IsDetailsOpen);
        Assert.Equal(27416, processes.Table.SelectedRow?.ProcessId);
    }

    [Fact]
    public void Arrow_keys_move_and_wrap_and_Escape_closes()
    {
        var (session, shell, _) = Create();
        using var _session = session;
        using var _shell = shell;
        var palette = shell.Palette;
        palette.Query = "s"; // Processes, Storage, Services, Startup, Users, Settings, Sample now, …
        var count = palette.Results.Count;
        Assert.True(count > 3);
        Assert.Equal(0, palette.SelectedIndex);

        Assert.True(palette.HandleKey(Key.Down));
        Assert.Equal(1, palette.SelectedIndex);
        Assert.True(palette.Results[1].IsSelected);
        Assert.False(palette.Results[0].IsSelected);
        palette.HandleKey(Key.Up);
        palette.HandleKey(Key.Up);
        Assert.Equal(count - 1, palette.SelectedIndex);
        palette.HandleKey(Key.Down);
        Assert.Equal(0, palette.SelectedIndex);
        Assert.False(palette.HandleKey(Key.A));

        Assert.True(palette.HandleKey(Key.Escape));
        Assert.False(palette.IsOpen);
        Assert.Equal("", palette.Query);
        Assert.Equal("overview", shell.CurrentPage?.Key); // nothing ran
    }

    [Fact]
    public void Nothing_matching_shows_the_empty_state()
    {
        var (session, shell, _) = Create();
        using var _session = session;
        using var _shell = shell;

        shell.Palette.Query = "zzzz-no-such-thing";

        Assert.True(shell.Palette.IsEmpty);
        Assert.Null(shell.Palette.SelectedItem);
        Assert.False(shell.Palette.HandleKey(Key.Enter));
    }

    [Fact]
    public void Actions_sample_toggle_the_time_axis_open_settings_and_restart()
    {
        var (session, shell, restart) = Create();
        using var _session = session;
        using var _shell = shell;
        var overview = Assert.IsType<OverviewViewModel>(shell.CurrentPage);
        Assert.True(overview.IsLogarithmic);

        void Run(string title)
        {
            shell.Palette.Query = title;
            Assert.Equal(title, shell.Palette.SelectedItem?.Title);
            shell.Palette.ExecuteSelected();
        }

        var samples = session.SampleNowCount;
        Run("Sample now");
        Assert.Equal(samples + 1, session.SampleNowCount);

        Run("Toggle time axis log/linear");
        Assert.False(overview.IsLogarithmic);
        Run("Toggle time axis log/linear");
        Assert.True(overview.IsLogarithmic);

        Run("Open settings");
        Assert.IsType<SettingsPageViewModel>(shell.CurrentPage);

        Run("Restart HELM");
        Assert.Single(restart.Launches);
    }

    [Fact]
    public void Keywords_find_actions_by_other_words()
    {
        var (session, shell, _) = Create();
        using var _session = session;
        using var _shell = shell;

        shell.Palette.Query = "lag";
        Assert.Equal("That was slow just now", shell.Palette.Results[0].Title);

        shell.Palette.Query = "snapshot";
        Assert.Equal("Sample now", shell.Palette.Results[0].Title);
    }
}
