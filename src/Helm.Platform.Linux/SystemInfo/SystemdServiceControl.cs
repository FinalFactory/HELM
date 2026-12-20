using Helm.Core.SystemInfo;

namespace Helm.Platform.Linux.SystemInfo;

/// <summary>
/// Starts and stops services with <c>systemctl --no-ask-password -- start|stop &lt;unit&gt;</c>. Without root, polkit
/// decides; <c>--no-ask-password</c> keeps systemctl from waiting for an interactive password agent, so a denied call
/// fails at once with systemctl's own message ("Interactive authentication required."), like Windows without
/// elevation. The name is validated strictly first (<see cref="SystemdUnitName.IsValidServiceName"/>).
/// </summary>
internal sealed class SystemdServiceControl(Systemctl systemctl) : IServiceControl
{
    public bool TryStart(string name, out string? failure) => Run("start", name, out failure);

    public bool TryStop(string name, out string? failure) => Run("stop", name, out failure);

    private bool Run(string verb, string name, out string? failure)
    {
        if (!SystemdUnitName.IsValidServiceName(name))
        {
            failure = $"'{name}' is not a valid systemd service name.";
            return false;
        }

        var result = systemctl.Run(Systemctl.ControlTimeout, ["--no-ask-password", "--no-pager"], verb, [name]);
        failure = result.Succeeded ? null : result.FailureMessage("systemctl " + verb);
        return result.Succeeded;
    }
}
