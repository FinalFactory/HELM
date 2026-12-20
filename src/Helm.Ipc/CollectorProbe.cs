using Helm.Ipc.Client;
using Helm.Ipc.Protocol;

namespace Helm.Ipc;

/// <summary>Asks whether a collector answers at a socket path, without starting a session.</summary>
public static class CollectorProbe
{
    /// <summary>
    /// The welcome of the collector listening at <paramref name="socketPath"/>, or null when none answers (no socket
    /// file, a stale file nobody listens on, or something that does not speak the protocol).
    /// </summary>
    public static WelcomeMessage? TryGetWelcome(string socketPath, TimeSpan timeout, string clientName = "helm probe")
    {
        ArgumentNullException.ThrowIfNull(socketPath);
        if (!CollectorPaths.IsValidSocketPath(socketPath, out _))
        {
            return null;
        }

        using var connection = ClientConnection.TryConnect(socketPath,
            new HelloMessage(IpcProtocol.MinVersion, IpcProtocol.MaxVersion, clientName, HelloOptions.None), timeout,
            out var welcome, out _);
        return connection is null ? null : welcome;
    }
}
