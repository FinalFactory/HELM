using Helm.App.ViewModels.Pages;
using Helm.App.ViewModels.Settings;

namespace Helm.App.Tests.Shell;

/// <summary>display.renderer: the setting chooses CPU or GPU rendering at start; HELM_RENDERER still overrides it.</summary>
public sealed class RendererSettingTests
{
    [Theory]
    [InlineData(null, "cpu", false)]
    [InlineData(null, "gpu", true)]
    [InlineData(null, null, false)]       // no settings file: the default, CPU
    [InlineData("", "gpu", true)]         // an empty variable is no override
    [InlineData("gpu", "cpu", true)]      // the variable wins (testing)
    [InlineData("software", "gpu", false)]
    [InlineData("cpu", "gpu", false)]
    [InlineData("GPU ", "cpu", true)]
    [InlineData("nonsense", "gpu", true)] // an unknown override is ignored, the setting stays
    public void The_environment_overrides_the_setting(string? variable, string? setting, bool gpu)
    {
        Assert.Equal(gpu, StartupOptions.ResolveGpuRendering(variable, setting));
    }

    [Fact]
    public void Settings_Display_offers_the_renderer_as_a_restart_setting()
    {
        using var session = new RecordingSession();
        var restart = new TestRestart();
        using var page = new SettingsPageViewModel(session, TestData.Inline, restart.Restart, () => "");
        var renderer = (ChoiceField)page.Draft.Fields.Single(f => f.Path == "display.renderer");
        Assert.Contains(page.Display.Groups.SelectMany(static g => g.Fields), f => ReferenceEquals(f, renderer));
        Assert.Equal(["CPU", "GPU"], renderer.Options.Select(static o => o.Label));
        Assert.True(renderer.Options[0].IsSelected);
        Assert.True(renderer.RequiresRestart);
        Assert.True(renderer.ShowsRestartChip);

        renderer.Options[1].SelectCommand.Execute(null);
        page.Draft.Apply();

        Assert.Equal("gpu", session.Settings.Display.Renderer);
        Assert.Contains(page.Draft.Messages, m => m.Contains("display.renderer", StringComparison.Ordinal));
        Assert.True(page.Draft.ShowRestartNow);
    }

    [Fact]
    public void A_renderer_change_restarts_the_app_even_when_a_separate_collector_could_restart()
    {
        using var session = new RecordingSession { CanRestartCollector = true };
        var restart = new TestRestart();
        using var page = new SettingsPageViewModel(session, TestData.Inline, restart.Restart, () => "");
        var renderer = (ChoiceField)page.Draft.Fields.Single(f => f.Path == "display.renderer");

        renderer.Options[1].SelectCommand.Execute(null);
        Assert.Equal("Restart HELM and apply", page.Draft.RestartAndApplyText); // the window is drawn by the app
        page.Draft.RestartAndApplyCommand.Execute(null);

        Assert.Equal(0, session.CollectorRestarts);
        Assert.Single(restart.Launches);
    }
}
