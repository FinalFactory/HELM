using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Helm.App.ViewModels.Pages;
using Helm.App.ViewModels.Palette;
using Helm.App.Views.Palette;
using Helm.Core.Sensors;
using Helm.Runtime;
using Helm.Runtime.Settings;

namespace Helm.App.Tests.Shell;

/// <summary>Palette, alerts and status bar in the real window; every test saves a frame to artifacts/ui-screenshots.</summary>
public sealed class ShellViewTests
{
    [AvaloniaFact]
    public void Ctrl_K_focuses_the_search_and_opens_the_palette()
    {
        using var fixture = new ShellFixture();
        var search = fixture.Find<TextBox>("FindBox");
        Assert.False(fixture.Find<Panel>("PaletteHost").IsVisible);

        fixture.Key(Key.K, RawInputModifiers.Control);

        Assert.True(search.IsFocused);
        Assert.True(fixture.ViewModel.Palette.IsOpen);
        Assert.True(fixture.Find<Panel>("PaletteHost").IsEffectivelyVisible);
        fixture.Save("Palette_open_empty_query");

        fixture.Key(Key.Escape);
        Assert.False(fixture.ViewModel.Palette.IsOpen);
        Assert.False(search.IsFocused);
    }

    [AvaloniaFact]
    public void Palette_open_with_results()
    {
        using var fixture = new ShellFixture();
        fixture.Key(Key.K, RawInputModifiers.Control);

        fixture.Type("fire");

        var palette = fixture.ViewModel.Palette;
        Assert.Equal("fire", palette.Query);
        Assert.Contains(palette.Results, r => r.Kind == PaletteItemKind.Process && r.Title == "Firefox");
        var results = fixture.Find<ItemsControl>("ResultList");
        Assert.Equal(palette.Results.Count, results.ItemCount);

        // The list sits under the search box, inside the window.
        var host = fixture.Find<Panel>("PaletteHost");
        var field = fixture.Find<Border>("FindField");
        var fieldBottom = field.TranslatePoint(new Point(0, field.Bounds.Height), fixture.Window)!.Value.Y;
        var hostTop = host.TranslatePoint(default, fixture.Window)!.Value.Y;
        Assert.InRange(hostTop - fieldBottom, 0, 8);
        var hostRight = host.TranslatePoint(new Point(host.Bounds.Width, 0), fixture.Window)!.Value.X;
        Assert.True(hostRight <= 1440, $"palette ends at {hostRight}");
        fixture.Save("Palette_open_with_results");

        fixture.Key(Key.Down);
        fixture.Key(Key.Up);
        Assert.Equal(0, palette.SelectedIndex);
        fixture.Key(Key.Enter);

        var processes = Assert.IsType<ProcessesPageViewModel>(fixture.ViewModel.CurrentPage);
        Assert.True(processes.IsDetailsOpen);
        Assert.False(palette.IsOpen);
    }

    [AvaloniaFact]
    public void Palette_pages_actions_and_processes_together()
    {
        using var fixture = new ShellFixture();
        fixture.Key(Key.K, RawInputModifiers.Control);
        fixture.Type("st");

        var kinds = fixture.ViewModel.Palette.Results.Select(r => r.Kind).Distinct().ToList();
        Assert.Contains(PaletteItemKind.Page, kinds);
        Assert.Contains(PaletteItemKind.Process, kinds);
        Assert.Equal("Storage", fixture.ViewModel.Palette.Results[0].Title);
        fixture.Save("Palette_mixed_results");
    }

    [AvaloniaFact]
    public void Clicking_a_palette_result_runs_it()
    {
        using var fixture = new ShellFixture();
        fixture.Key(Key.K, RawInputModifiers.Control);
        fixture.Type("hard");
        var row = fixture.All<Button>().First(b => b.Classes.Contains("result"));

        fixture.Click(row);

        Assert.Equal("hardware", fixture.ViewModel.CurrentPage?.Key);
        Assert.False(fixture.ViewModel.Palette.IsOpen);
    }

    [AvaloniaFact]
    public void Clicking_outside_closes_the_palette()
    {
        using var fixture = new ShellFixture();
        fixture.Key(Key.K, RawInputModifiers.Control);
        fixture.Type("proc");
        Assert.True(fixture.ViewModel.Palette.IsOpen);

        fixture.Click(fixture.Find<Control>("PageHost"));

        Assert.False(fixture.ViewModel.Palette.IsOpen);
        Assert.Equal("overview", fixture.ViewModel.CurrentPage?.Key);
    }

    [AvaloniaFact]
    public void Palette_nothing_matches()
    {
        using var fixture = new ShellFixture();
        fixture.Key(Key.K, RawInputModifiers.Control);
        fixture.Type("zzqq");

        Assert.True(fixture.Find<TextBlock>("EmptyText").IsEffectivelyVisible);
        fixture.Save("Palette_nothing_matches");
    }

    [AvaloniaFact]
    public void Alert_toast_and_status_bar_indicator()
    {
        var settings = new HelmSettings();
        settings.Alerts.Rules.Add(new AlertRule
        {
            Id = "cpu", Name = "CPU busy", Sensor = "role:CpuTotalUtilization", Threshold = 90, DurationSeconds = 60,
        });
        using var fixture = new ShellFixture(settings);
        var indicator = fixture.Find<TextBlock>("AlertsIndicatorText");
        Assert.Equal("no alerts", indicator.Text);
        Assert.DoesNotContain("warn", indicator.Classes);
        Assert.False(fixture.Find<Panel>("ToastHost").IsVisible);

        var cpu = fixture.Session.Latest.Catalog.FindFirst(SensorRole.CpuTotalUtilization)!;
        fixture.Session.RaiseAlert(new AlertEvent("cpu", "CPU busy", cpu.Id, 96.4, TestData.Start.AddMinutes(-2), null));
        fixture.Advance(1);

        Assert.Equal("1 alert", indicator.Text);
        Assert.Contains("warn", indicator.Classes);
        Assert.True(fixture.Find<Panel>("ToastHost").IsEffectivelyVisible);
        Assert.Equal("CPU busy", fixture.Find<TextBlock>("ToastTitle").Text);
        var toast = fixture.Find<Panel>("ToastHost");
        var toastBottom = toast.TranslatePoint(new Point(toast.Bounds.Width, toast.Bounds.Height), fixture.Window)!.Value;
        Assert.True(toastBottom.X <= 1440 && toastBottom.Y <= 900 - 28, $"toast ends at {toastBottom}");
        fixture.Save("Alert_toast");

        // The toast hides itself when its timer fires.
        fixture.Timers[^1]();
        ShellFixture.Pump();
        Assert.False(fixture.Find<Panel>("ToastHost").IsVisible);
    }

    [AvaloniaFact]
    public void Alerts_flyout_lists_firing_and_recent_alerts()
    {
        using var fixture = new ShellFixture();
        var cpu = fixture.Session.Latest.Catalog.FindFirst(SensorRole.CpuTotalUtilization)!;
        var memory = fixture.Session.Latest.Catalog.FindFirst(SensorRole.MemoryUsed)!;
        fixture.Session.RaiseAlert(new AlertEvent("mem", "Memory nearly full", memory.Id, 60e9,
            TestData.Start.AddMinutes(-40), TestData.Start.AddMinutes(-31)));
        fixture.Session.RaiseAlert(new AlertEvent("cpu", "CPU busy", cpu.Id, 96.4, TestData.Start.AddMinutes(-2), null));
        ShellFixture.Pump();
        fixture.Timers[^1]();

        fixture.Click(fixture.Find<Button>("AlertsIndicator"));

        Assert.True(fixture.ViewModel.Alerts.IsListOpen);
        Assert.Equal(2, fixture.Find<ItemsControl>("AlertList").ItemCount);
        fixture.Save("Alerts_flyout");

        fixture.Click(fixture.Find<Control>("PageHost"));
        Assert.False(fixture.ViewModel.Alerts.IsListOpen);
    }

    [AvaloniaFact]
    public void Status_bar_shows_the_collector_from_the_session()
    {
        using var fixture = new ShellFixture();

        Assert.Equal("collector: in-process · not elevated", fixture.Find<TextBlock>("CollectorText").Text);
        Assert.Equal(typeof(PaletteDropdown), fixture.Find<PaletteDropdown>("PaletteDropdown").GetType());
        fixture.Save("Shell_status_bar");
    }

    [AvaloniaFact]
    public void Accent_setting_recolours_the_shared_accent_brush()
    {
        using var fixture = new ShellFixture();
        Assert.True(fixture.Window.TryFindResource("Helm.Brush.Accent", out var resource));
        var brush = Assert.IsType<Avalonia.Media.SolidColorBrush>(resource);
        var original = brush.Color;
        try
        {
            var settings = fixture.Session.Settings;
            settings.Display.Accent = "#FF8800";
            fixture.Session.ApplySettings(settings);
            ShellFixture.Pump();

            Assert.Equal(Avalonia.Media.Color.Parse("#FF8800"), brush.Color);
            fixture.Save("Shell_accent_orange");
        }
        finally
        {
            // The brush is shared by every window of the test run.
            brush.Color = original;
        }
    }

    [AvaloniaFact]
    public void Compact_density_shortens_table_rows()
    {
        var settings = new HelmSettings();
        settings.Display.Density = Density.Compact;
        using var fixture = new ShellFixture(settings);
        fixture.Advance(2);

        Assert.Contains("compact", fixture.Window.Classes);
        var row = fixture.All<ListBoxItem>().First();
        Assert.Equal(25, row.Bounds.Height);
        fixture.Save("Overview_compact_density");
    }
}
