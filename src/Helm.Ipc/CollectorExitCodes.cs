namespace Helm.Ipc;

/// <summary>Exit codes of <c>helm-collector</c> (docs/collector.md). Supervisors and the app read them.</summary>
public static class CollectorExitCodes
{
    /// <summary>Stopped normally, or another collector already serves the socket.</summary>
    public const int Stopped = 0;

    /// <summary>Failed; the log says why.</summary>
    public const int Failed = 1;

    /// <summary>Bad command-line arguments.</summary>
    public const int BadArguments = 2;

    /// <summary>
    /// A client asked for a restart (<c>RestartCollector</c>): the history was flushed and the socket removed. Under a
    /// supervisor (systemd <c>Restart=on-failure</c>, launchd <c>KeepAlive</c>/<c>SuccessfulExit=false</c>) the
    /// non-zero code makes it start the collector again; without one, the collector started its successor itself
    /// before exiting.
    /// </summary>
    public const int Restart = 3;
}
