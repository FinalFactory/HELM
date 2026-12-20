using System.Diagnostics;
using Helm.Core.History;
using Helm.Core.Network;
using Helm.Core.Sensors;
using Helm.Ipc.Protocol;

namespace Helm.Ipc.Client;

/// <summary>
/// The collector's network activity. Application lists and connection logs are cached for a second per question;
/// traffic reads go through a <see cref="RemoteHistory"/> cache with the activity's own tiers (the same segment rules
/// as the sensor history), kept current after every frame by the session, so a graph can read every pixel column on
/// every sample without a round trip each.
/// </summary>
/// <remarks>Thread-safe. A collector without network activity (or an older one) answers nothing: empty lists, no traffic.</remarks>
internal sealed class RemoteNetworkActivity : INetworkActivity
{
    private static readonly TimeSpan CacheTime = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan InfoCacheTime = TimeSpan.FromSeconds(5);

    /// <summary>Two questions whose <c>since</c> differs by less than this are the same question (views ask with "now - span").</summary>
    private static readonly TimeSpan SinceTolerance = TimeSpan.FromSeconds(1);

    private readonly RemoteSession _session;
    private readonly Lock _lock = new();
    private (NetworkActivityInfoMessage? Info, long At)? _info;
    private (DateTimeOffset Since, long At, IReadOnlyList<AppTraffic> Apps)? _apps;
    private (DateTimeOffset Since, string? App, long At, IReadOnlyList<ConnectionLogEntry> Entries)? _log;
    private (HistoryReadEntry Entry, long At, HistoryPoint[] Points)? _directRead;

    public RemoteNetworkActivity(RemoteSession session)
    {
        _session = session;
        Traffic = new RemoteHistory(session, MessageType.NetworkTrafficRead);
    }

    /// <summary>The traffic cache; the session keeps it current after every frame.</summary>
    public RemoteHistory Traffic { get; }

    public bool MeasuresTraffic => Info()?.MeasuresTraffic ?? false;

    public IReadOnlyList<AppTraffic> GetApps(DateTimeOffset since)
    {
        lock (_lock)
        {
            if (_apps is { } cached && Close(cached.Since, since) && Stopwatch.GetElapsedTime(cached.At) < CacheTime)
            {
                return cached.Apps;
            }
        }

        IReadOnlyList<AppTraffic> apps = _session.TryCall(MessageType.NetworkApps, w => MessageCodec.WriteTime(w, since),
            static (ref MessageReader r) => MessageCodec.ReadAppTraffic(ref r), out var result) ? result : [];
        lock (_lock)
        {
            _apps = (since, Stopwatch.GetTimestamp(), apps);
        }

        return apps;
    }

    public IReadOnlyList<ConnectionLogEntry> GetConnectionLog(DateTimeOffset since, string? appKey = null)
    {
        lock (_lock)
        {
            if (_log is { } cached && Close(cached.Since, since) &&
                string.Equals(cached.App, appKey, StringComparison.Ordinal) && Stopwatch.GetElapsedTime(cached.At) < CacheTime)
            {
                return cached.Entries;
            }
        }

        var request = new ConnectionLogRequest(since, appKey);
        IReadOnlyList<ConnectionLogEntry> entries = _session.TryCall(MessageType.ConnectionLog,
            w => MessageCodec.Write(w, request), static (ref MessageReader r) => MessageCodec.ReadConnectionLog(ref r),
            out var result) ? result : [];
        lock (_lock)
        {
            _log = (since, appKey, Stopwatch.GetTimestamp(), entries);
        }

        return entries;
    }

    public int ReadTraffic(string appKey, TrafficDirection direction, DateTimeOffset oldest, DateTimeOffset newest,
        TimeSpan resolution, Span<HistoryPoint> destination)
    {
        ArgumentNullException.ThrowIfNull(appKey);
        if (appKey.Length == 0 || destination.IsEmpty || newest < oldest || Info() is not { } info)
        {
            return 0;
        }

        var id = new SensorId(MessageCodec.TrafficId(appKey, direction));
        if (info.Tiers.Count > 0)
        {
            return Traffic.Read(id, oldest, newest, resolution, destination);
        }

        // A collector that does not say its tiers: ask directly, cached for a second per identical question.
        return ReadDirect(new HistoryReadEntry(id, oldest, newest, resolution,
            Math.Min(destination.Length, IpcProtocol.MaxHistoryPointsPerRequest)), destination);
    }

    /// <summary>A new connection, or none: nothing cached from the previous collector.</summary>
    public void Reset()
    {
        lock (_lock)
        {
            _info = null;
            _apps = null;
            _log = null;
            _directRead = null;
        }

        Traffic.Reset([]);
    }

    /// <summary>
    /// The collector's answer to <see cref="MessageType.NetworkActivityInfo"/>, cached a few seconds; null when it was
    /// not answered (an older collector, or none connected), which is cached as well so reads do not ask every time.
    /// </summary>
    private NetworkActivityInfoMessage? Info()
    {
        lock (_lock)
        {
            if (_info is { } cached && Stopwatch.GetElapsedTime(cached.At) < InfoCacheTime)
            {
                return cached.Info;
            }
        }

        var info = _session.TryCall(MessageType.NetworkActivityInfo, null,
            static (ref MessageReader r) => MessageCodec.ReadNetworkActivityInfo(ref r), out var answer) ? answer : null;
        lock (_lock)
        {
            _info = (info, Stopwatch.GetTimestamp());
        }

        if (info is not null && !Traffic.Tiers.SequenceEqual(info.Tiers))
        {
            Traffic.Reset(info.Tiers);
        }

        return info;
    }

    private int ReadDirect(HistoryReadEntry entry, Span<HistoryPoint> destination)
    {
        HistoryPoint[]? points = null;
        lock (_lock)
        {
            if (_directRead is { } cached && cached.Entry == entry && Stopwatch.GetElapsedTime(cached.At) < CacheTime)
            {
                points = cached.Points;
            }
        }

        if (points is null)
        {
            points = _session.TryCall(MessageType.NetworkTrafficRead,
                w => MessageCodec.Write(w, (IReadOnlyList<HistoryReadEntry>)[entry]),
                static (ref MessageReader r) => MessageCodec.ReadHistoryResults(ref r), out var results) &&
                results.Length == 1
                ? results[0].Points
                : [];
            lock (_lock)
            {
                _directRead = (entry, Stopwatch.GetTimestamp(), points);
            }
        }

        var count = Math.Min(points.Length, destination.Length);
        points.AsSpan(0, count).CopyTo(destination);
        return count;
    }

    private static bool Close(DateTimeOffset a, DateTimeOffset b) => (a - b).Duration() < SinceTolerance;
}
