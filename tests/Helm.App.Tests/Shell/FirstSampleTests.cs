using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Helm.App.ViewModels;
using Helm.Core.Sensors;

namespace Helm.App.Tests.Shell;

/// <summary>
/// The window shows before an in-process session's first sample: every page must look calm until it comes (dashes,
/// "waiting", "Reading …"), never an error or a broken layout, and fill in once it arrives.
/// </summary>
public sealed class FirstSampleTests
{
    private static readonly string[] PageKeys =
    [
        "overview", "processes", "performance", "network", "storage", "services", "startup", "users", "hardware",
        "history", "incidents", "power", "settings",
    ];

    private static readonly string[] Alarming = ["error", "exception", "failed", "nan", "infinity", "-∞", "∞"];

    /// <summary>Claims about the machine that nobody could know before the first sample.</summary>
    private static readonly string[] Claims =
    [
        "not available on this platform", "reports none", "lists none", "No power sensors on this machine",
        "No battery or UPS detected", "no CPU package or GPU board power sensor", "No graphs.",
    ];

    [AvaloniaFact]
    public void The_window_and_overview_never_wait_for_the_platform_before_it_is_ready()
    {
        // Regression: the title bar read Host and the Overview read Incidents while an in-process session was still
        // starting, which blocked the first frame for ~380 ms.
        var session = RecordingSession.NotYetStarted();
        session.StrictReadiness = true;
        using var fixture = new ShellFixture(session: session);
        ShellFixture.Pump();
        Assert.Equal(SensorFormatter.NotAvailable, fixture.ViewModel.HostName);

        session.Start();
        ShellFixture.Pump();

        Assert.NotEqual(SensorFormatter.NotAvailable, fixture.ViewModel.HostName);
    }

    [AvaloniaFact]
    public void Every_page_is_calm_before_the_first_sample_and_fills_in_after_it()
    {
        using var fixture = new ShellFixture(session: RecordingSession.NotYetStarted());
        Assert.False(fixture.ViewModel.IsLive);
        Assert.Equal("waiting · 1 s", fixture.ViewModel.SamplingState);
        Assert.False(fixture.ViewModel.HasSamplingProblem);

        var problems = new List<string>();
        foreach (var key in PageKeys)
        {
            fixture.ViewModel.Navigate(key);
            ShellFixture.Pump();
            fixture.Save("Before_first_sample_" + key);
            foreach (var text in fixture.Window.GetVisualDescendants().OfType<TextBlock>()
                         .Where(static t => t.IsEffectivelyVisible && !string.IsNullOrEmpty(t.Text)))
            {
                var words = text.Text!.ToLowerInvariant();
                // "failed" is a real service state in the demo list (Docker), not the page failing.
                if (Alarming.Any(a => words.Split(' ', '.', ',', ':', '(', ')').Contains(a) &&
                        !(key == "services" && a == "failed" && text.Text == "failed")))
                {
                    problems.Add($"{key}: '{text.Text}'");
                }

                if (Claims.Any(c => text.Text!.Contains(c, StringComparison.Ordinal)))
                {
                    problems.Add($"{key} claims before the first sample: '{text.Text}'");
                }
            }
        }

        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));
        fixture.ViewModel.Navigate("processes");
        ShellFixture.Pump();
        Assert.True(fixture.Find<TextBlock>("CollectingText").IsEffectivelyVisible);

        fixture.Session.Start();
        fixture.ViewModel.Navigate("overview");
        ShellFixture.Pump();
        var overview = Assert.IsType<OverviewViewModel>(fixture.ViewModel.CurrentPage);
        Assert.NotEqual(SensorFormatter.NotAvailable, overview.CpuValue);
        Assert.True(fixture.ViewModel.IsLive);
    }
}
