using Avalonia;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.VisualTree;
using Helm.App.ViewModels;
using Helm.App.ViewModels.Pages;

namespace Helm.App.Tests.Shell;

/// <summary>Regression tests for the shell findings of the UX review (artifacts/fix-c.json, key "app").</summary>
public sealed class ReviewFixesTests
{
    private static readonly string[] PageKeys =
    [
        "overview", "processes", "performance", "network", "storage", "services", "startup", "users", "hardware",
        "history", "incidents", "power", "settings",
    ];

    [AvaloniaFact]
    public void A_pending_service_confirmation_survives_the_periodic_refresh()
    {
        using var fixture = new ShellFixture();
        fixture.ViewModel.Navigate("services");
        ShellFixture.Pump();
        var page = Assert.IsType<ServicesPageViewModel>(fixture.ViewModel.CurrentPage);
        page.SelectedRow = page.Rows.First(r => r.IsRunning);
        ShellFixture.Pump();
        fixture.Click(fixture.Find<Button>("StopServiceButton"));
        Assert.True(page.IsConfirming);

        page.Refresh(); // what the 5 s refresh does while the page is shown
        ShellFixture.Pump();

        Assert.NotNull(page.SelectedRow);
        Assert.True(page.IsConfirming, "the periodic refresh dropped the pending confirmation");
    }

    [AvaloniaFact]
    public void Tabbing_out_of_the_search_box_closes_the_palette()
    {
        using var fixture = new ShellFixture();
        fixture.Key(Key.Tab); // the search box is the first tab stop; focusing it opens the palette
        Assert.True(fixture.Find<TextBox>("FindBox").IsFocused);
        Assert.True(fixture.ViewModel.Palette.IsOpen);

        fixture.Key(Key.Tab);

        Assert.False(fixture.Find<TextBox>("FindBox").IsFocused);
        Assert.False(fixture.ViewModel.Palette.IsOpen);
    }

    [AvaloniaFact]
    public void Every_button_and_switch_has_a_readable_accessible_name()
    {
        using var fixture = new ShellFixture();
        var problems = new List<string>();
        foreach (var key in PageKeys)
        {
            fixture.ViewModel.Navigate(key);
            ShellFixture.Pump();
            if (fixture.ViewModel.CurrentPage is SettingsPageViewModel settings)
            {
                // Every settings section, so the module switches and section buttons are all checked.
                foreach (var section in settings.Sections)
                {
                    settings.SelectSection(section.Key);
                    ShellFixture.Pump();
                    Collect(fixture, key + "/" + section.Title, problems);
                }

                continue;
            }

            Collect(fixture, key, problems);
        }

        fixture.Key(Key.K, RawInputModifiers.Control); // the palette's result buttons
        fixture.Type("s");
        Collect(fixture, "palette", problems);

        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems.Distinct()));
    }

    [AvaloniaFact]
    public void The_keyboard_focus_ring_uses_the_accent()
    {
        using var fixture = new ShellFixture();
        Assert.True(fixture.Window.TryFindResource("Helm.Brush.Accent", out var accent));
        Assert.True(fixture.Window.TryFindResource("SystemControlFocusVisualPrimaryBrush", fixture.Window.ActualThemeVariant,
            out var focus));
        Assert.Same(accent, focus); // one brush: a changed accent recolours the focus ring too

        // Tab to the first navigation entry and look for the accent around it.
        var target = fixture.All<Button>().First(b => b.Tag as string == "overview");
        for (var i = 0; i < 12 && !target.IsFocused; i++)
        {
            fixture.Key(Key.Tab);
        }

        Assert.True(target.IsFocused);
        fixture.Save("Focus_ring_on_navigation");
        var color = ((ISolidColorBrush)accent!).Color;
        using var frame = fixture.Window.CaptureRenderedFrame()!;
        var bounds = new Rect(target.TranslatePoint(default, fixture.Window)!.Value, target.Bounds.Size).Inflate(4);
        Assert.True(CountColor(frame, bounds, color) > 20, "no accent-coloured focus ring around the focused entry");
    }

    [AvaloniaFact]
    public void A_hidden_overview_and_history_skip_samples_and_catch_up_when_shown()
    {
        using var fixture = new ShellFixture();
        var overview = Assert.IsType<OverviewViewModel>(fixture.ViewModel.CurrentPage);
        fixture.ViewModel.Navigate("history");
        var history = Assert.IsType<HistoryPageViewModel>(fixture.ViewModel.CurrentPage);
        fixture.ViewModel.Navigate("performance");
        ShellFixture.Pump();
        var overviewBefore = overview.UpdateCount;
        var historyBefore = history.UpdateCount;

        fixture.Advance(5);

        Assert.Equal(overviewBefore, overview.UpdateCount);
        Assert.Equal(historyBefore, history.UpdateCount);

        fixture.ViewModel.Navigate("overview");
        ShellFixture.Pump();
        Assert.Equal(fixture.Session.Latest.Time, overview.Now); // caught up at once
    }

    private static void Collect(ShellFixture fixture, string where, List<string> problems)
    {
        foreach (var control in fixture.Window.GetVisualDescendants().OfType<Control>())
        {
            if (control is not (Button or ToggleButton) || !control.IsEffectivelyVisible)
            {
                continue;
            }

            var name = ControlAutomationPeer.CreatePeerForElement(control).GetName();
            if (string.IsNullOrWhiteSpace(name) || name.StartsWith("Avalonia.", StringComparison.Ordinal))
            {
                var path = string.Join(" < ", control.GetVisualAncestors().OfType<Control>()
                    .Where(a => !string.IsNullOrEmpty(a.Name)).Take(2).Select(a => a.Name));
                problems.Add($"{where}: {control.GetType().Name} '{control.Name}' in {path}: name '{name}'");
            }
        }
    }

    private static int CountColor(Bitmap frame, Rect bounds, Color color)
    {
        var width = frame.PixelSize.Width;
        var height = frame.PixelSize.Height;
        var pixels = new byte[width * height * 4];
        unsafe
        {
            fixed (byte* p = pixels)
            {
                frame.CopyPixels(new PixelRect(0, 0, width, height), (nint)p, pixels.Length, width * 4);
            }
        }

        var bgra = frame.Format is not { } format || format == Avalonia.Platform.PixelFormat.Bgra8888;
        var count = 0;
        for (var y = Math.Max(0, (int)bounds.Y); y < Math.Min(height, (int)bounds.Bottom); y++)
        {
            for (var x = Math.Max(0, (int)bounds.X); x < Math.Min(width, (int)bounds.Right); x++)
            {
                var i = ((y * width) + x) * 4;
                var (first, third) = bgra ? (color.B, color.R) : (color.R, color.B);
                if (Math.Abs(pixels[i] - first) < 24 && Math.Abs(pixels[i + 1] - color.G) < 24 &&
                    Math.Abs(pixels[i + 2] - third) < 24)
                {
                    count++;
                }
            }
        }

        return count;
    }
}
