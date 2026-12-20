using Helm.Runtime;

namespace Helm.App.Services;

/// <summary>
/// What "Restart and apply" restarts (spec section 10): the collector process when the session talks to one that can
/// restart itself (a separate collector at login or as a service holds the history, the modules and their native
/// memory; the window stays open and reconnects), otherwise HELM itself through <see cref="AppRestart"/>.
/// </summary>
public sealed class RestartTarget
{
    private readonly IHelmSession _session;
    private readonly AppRestart _app;

    public RestartTarget(IHelmSession session, AppRestart app)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(app);
        _session = session;
        _app = app;
    }

    /// <summary>A restart restarts the collector, not the app (asked each time: a reconnected collector may differ).</summary>
    public bool RestartsCollector => _session.CanRestartCollector;

    /// <summary>Something can be restarted; otherwise the UI hides the restart buttons.</summary>
    public bool IsAvailable => RestartsCollector || _app.IsAvailable;

    /// <summary>"Restart collector and apply" or "Restart HELM and apply".</summary>
    public string RestartAndApplyText => RestartAndApplyTextFor(app: false);

    /// <summary>"Restart collector" or "Restart HELM".</summary>
    public string RestartNowText => RestartNowTextFor(app: false);

    /// <param name="app">The change needs the app to restart, whatever the collector can do.</param>
    public string RestartAndApplyTextFor(bool app) =>
        !app && RestartsCollector ? "Restart collector and apply" : "Restart HELM and apply";

    /// <param name="app">The change needs the app to restart, whatever the collector can do.</param>
    public string RestartNowTextFor(bool app) => !app && RestartsCollector ? "Restart collector" : "Restart HELM";

    /// <summary>"the collector" or "HELM", for prose that names what restarts.</summary>
    /// <param name="app">The change needs the app to restart, whatever the collector can do.</param>
    public string TargetNameFor(bool app) => !app && RestartsCollector ? "the collector" : "HELM";

    /// <summary>
    /// Restarts the collector (once it agreed; the session then reconnects by itself) or the app. Returns what was
    /// restarted, <see cref="RestartKind.Refused"/> with the collector's reason when it declined, or null when nothing
    /// could be restarted (no restart available, or the app's shutdown was cancelled).
    /// </summary>
    /// <param name="app">Restart the app even when a separate collector could restart (a change of the window itself).</param>
    /// <param name="failure">Why the collector declined; null otherwise.</param>
    public RestartKind? Restart(bool app, out string? failure)
    {
        failure = null;
        if (!app && RestartsCollector)
        {
            // The collector holds the modules and settings: restarting the app instead would not apply anything.
            return _session.TryRestartCollector(out failure) ? RestartKind.Collector : RestartKind.Refused;
        }

        return _app.Restart() ? RestartKind.App : null;
    }
}

public enum RestartKind
{
    Collector,
    App,

    /// <summary>The collector declined to restart (or could not be asked); the reason is reported.</summary>
    Refused,
}
