using Helm.App.Services;

namespace Helm.App.Tests.Shell;

/// <summary>An <see cref="AppRestart"/> that records instead of shutting down and starting processes.</summary>
internal sealed class TestRestart
{
    public TestRestart(bool cancelShutdown = false, string? executable = "C:/apps/helm/helm.exe")
    {
        Restart = new AppRestart(executable, ["--demo"], (path, args) => Launches.Add((path, [.. args])), afterExit =>
        {
            Shutdowns++;
            if (cancelShutdown)
            {
                return false;
            }

            // The real lifetime runs this after the session was disposed.
            afterExit();
            return true;
        });
    }

    public AppRestart Restart { get; }

    public int Shutdowns { get; private set; }

    public List<(string Path, string[] Arguments)> Launches { get; } = [];
}
