using Helm.Core.History;

namespace Helm.Core.Network;

/// <param name="AppKey">Application group (<c>ProcessInfo.GroupKey</c>), or "system" for sockets without a known process.</param>
/// <param name="Name">Display name.</param>
/// <param name="ReceivedBytes">Bytes received in the range, or NaN when per-app traffic is not measured here.</param>
/// <param name="SentBytes">Bytes sent in the range, or NaN.</param>
/// <param name="Connections">Distinct remote endpoints seen in the range.</param>
public sealed record AppTraffic(string AppKey, string Name, double ReceivedBytes, double SentBytes, int Connections);

/// <param name="AppKey">Application group.</param>
/// <param name="Name">Application display name.</param>
/// <param name="Protocol">TCP or UDP.</param>
/// <param name="RemoteAddress">Remote address text.</param>
/// <param name="RemotePort">Remote port.</param>
/// <param name="FirstSeen">First time HELM saw it.</param>
/// <param name="LastSeen">Last time HELM saw it.</param>
/// <param name="IsOpen">Still open at the latest scan.</param>
public sealed record ConnectionLogEntry(string AppKey, string Name, TransportProtocol Protocol, string RemoteAddress,
    int RemotePort, DateTimeOffset FirstSeen, DateTimeOffset LastSeen, bool IsOpen);

public enum TrafficDirection : byte
{
    Receive,
    Send,
}

/// <summary>
/// Network activity history, GlassWire-style: which applications used the network, how much, and which remote
/// endpoints they talked to, over the retained history. Recorded by the collector from periodic connection scans and
/// per-process traffic (when the platform measures it). Thread-safe.
/// </summary>
public interface INetworkActivity
{
    /// <summary>Whether per-app byte counts are measured (Windows needs elevation, Linux covers TCP).</summary>
    bool MeasuresTraffic { get; }

    /// <summary>Applications active between <paramref name="since"/> and now, busiest first.</summary>
    IReadOnlyList<AppTraffic> GetApps(DateTimeOffset since);

    /// <summary>Remote endpoints seen since <paramref name="since"/>, newest last-seen first; filtered to one app when given.</summary>
    IReadOnlyList<ConnectionLogEntry> GetConnectionLog(DateTimeOffset since, string? appKey = null);

    /// <summary>One app's traffic over a range; same tier rules as <see cref="IHistoryReader.Read"/> (bytes per second).</summary>
    int ReadTraffic(string appKey, TrafficDirection direction, DateTimeOffset oldest, DateTimeOffset newest,
        TimeSpan resolution, Span<HistoryPoint> destination);
}

/// <summary>Activity history that records nothing (module off, or a platform without connection listing).</summary>
public sealed class EmptyNetworkActivity : INetworkActivity
{
    public static EmptyNetworkActivity Instance { get; } = new();

    public bool MeasuresTraffic => false;

    public IReadOnlyList<AppTraffic> GetApps(DateTimeOffset since) => [];

    public IReadOnlyList<ConnectionLogEntry> GetConnectionLog(DateTimeOffset since, string? appKey = null) => [];

    public int ReadTraffic(string appKey, TrafficDirection direction, DateTimeOffset oldest, DateTimeOffset newest,
        TimeSpan resolution, Span<HistoryPoint> destination) => 0;
}
