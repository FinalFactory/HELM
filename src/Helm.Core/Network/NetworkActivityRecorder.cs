using System.Buffers;
using System.Net;
using System.Runtime.InteropServices;
using Helm.Core.History;
using Helm.Core.Processes;
using Helm.Core.Sensors;

namespace Helm.Core.Network;

/// <summary>
/// Records network activity, GlassWire-style (<see cref="INetworkActivity"/>): at every <see cref="Scan"/> it lists
/// the sockets (<see cref="INetworkConnectionSource"/>), attributes them to applications through the latest process
/// list, keeps a bounded log of the remote endpoints each application talked to, and records each application's
/// receive and send rate into a tiered history.
/// </summary>
/// <remarks>
/// <para>
/// <b>Applications.</b> A socket belongs to the application group (<see cref="ProcessInfo.GroupKey"/>) of its
/// process in the latest process list. Sockets without a process (pid 0, other users' sockets without root) or whose
/// process is not in the list (it started after the last process read) are grouped under <see cref="SystemAppKey"/>.
/// So is every socket while the process list is older than <see cref="MaxProcessAge"/>: pids are reused quickly, and
/// an old list would put a new process's connections under whatever application had its pid then.
/// </para>
/// <para>
/// <b>Connection log.</b> Keyed by (application, protocol, remote address, remote port), with first and last seen and
/// whether it was open at the latest scan. Listening and unconnected sockets (no remote endpoint), loopback
/// connections (local IPC between programs) and sockets in TIME_WAIT or CLOSED (already over, and usually without a
/// process) are not logged. At
/// <see cref="NetworkActivityOptions.MaxConnections"/> the 10 % seen longest ago are dropped, and entries not seen for
/// longer than the traffic history reaches (its longest tier: 24 h by default) expire. A connection counts as open
/// while the latest successful listing showed it (a listing that failed changes nothing).
/// </para>
/// <para>
/// <b>Traffic.</b> Per application, from the latest process list's per-process network rates
/// (<see cref="ProcessExtendedInfo.NetworkReceiveRate"/>, summed per group) while that list is newer than
/// <see cref="MaxProcessAge"/>; otherwise from per-connection byte counters when the connection source reports them
/// (summed per application, as rates since the previous scan). Each scan records one value per application that had
/// traffic or already has a traffic history and is still present (0 = measured nothing); an application that is gone
/// gets a gap. When scans are further apart than the finest tier's resolution (background scans every 30 s, 10 s
/// buckets), the value is recorded once per finest bucket since the previous scan (up to <see cref="MaxScanGap"/>),
/// so totals and graphs cover the whole time instead of one bucket per scan. Stored in a <see cref="HistoryStore"/> keyed <c>net/&lt;hash&gt;/rx</c> and <c>/tx</c>, so it has the
/// tiers, min/avg/max buckets, the fixed-size crash-safe file and least-recently-used eviction of the process history.
/// Byte totals (<see cref="GetApps"/>) integrate the bucket averages over time; a bucket that was only partly sampled
/// counts as if its average held for the whole bucket.
/// </para>
/// <para>
/// <b>Files.</b> The traffic history (<see cref="NetworkActivityOptions.FilePath"/>, fixed size) and the connection
/// log with the application names (<see cref="NetworkActivityOptions.LogPath"/>, versioned, rewritten atomically as a
/// whole; a damaged file is reported and replaced). New, expired or evicted entries and new application names are
/// saved within a minute; a connection that is merely still open (only its last-seen time moved) at most every
/// 15 minutes; everything on <see cref="Flush"/> / <see cref="Dispose"/>. A full log is about 0.4 MB: rewriting it
/// every minute would cost about 0.5 GB of writes a day, ten times the history's disk budget.
/// </para>
/// <para>
/// <b>Threading.</b> <see cref="Scan"/> may be called from any thread (one at a time is enforced); it allocates (the
/// connection list, new log entries). All reads are thread-safe.
/// </para>
/// </remarks>
public sealed class NetworkActivityRecorder : INetworkActivity, IDisposable
{
    /// <summary>Application key of sockets without a known process.</summary>
    public const string SystemAppKey = "system";

    private const string SystemAppName = "System";
    private static readonly TimeSpan SaveInterval = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan LastSeenSaveInterval = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan ExpiryInterval = TimeSpan.FromMinutes(1);

    private readonly INetworkConnectionSource? _connections;
    private readonly Func<ProcessSnapshot> _processes;
    private readonly HistoryStore _store;
    private readonly TimeProvider _time;
    private readonly string? _logPath;
    private readonly int _maxConnections;
    private readonly TimeSpan _retention;
    private readonly Lock _lock = new();
    private readonly Lock _fileLock = new();

    // Under _lock.
    private readonly Dictionary<string, App> _apps = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _keyById = new(StringComparer.Ordinal);
    private readonly Dictionary<LogKey, LogEntry> _log = [];
    private readonly Dictionary<SocketKey, SocketBytes> _sockets = [];
    private readonly Dictionary<int, ProcessInfo> _byPid = [];
    private readonly Dictionary<string, TrafficSum> _sums = new(StringComparer.Ordinal);
    private SensorId[] _ids = [];
    private double[] _values = [];
    private long _scan;
    private long _listedScan;
    private DateTimeOffset? _lastScanTime;
    private DateTimeOffset _savedAt = DateTimeOffset.MinValue;
    private DateTimeOffset _expiredAt = DateTimeOffset.MinValue;
    private int _changes;
    private int _savedChanges;
    private bool _touched;
    private bool _disposed;

    private long _maxProcessAgeTicks = TimeSpan.FromSeconds(90).Ticks;
    private long _maxScanGapTicks = TimeSpan.FromMinutes(5).Ticks;
    private volatile Listing? _listing;
    private int _scanning;
    private volatile bool _measures;
    private volatile string? _diagnostic;
    private volatile string? _fileDiagnostic;

    /// <param name="options">Files, tiers and caps.</param>
    /// <param name="connections">The platform's socket list, or null (then only per-process traffic is recorded).</param>
    /// <param name="processes">The latest process list (the tracker's), read at every scan.</param>
    public NetworkActivityRecorder(NetworkActivityOptions options, INetworkConnectionSource? connections,
        Func<ProcessSnapshot> processes)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(processes);
        ArgumentOutOfRangeException.ThrowIfLessThan(options.MaxConnections, 1);
        _connections = connections;
        _processes = processes;
        _time = options.TimeProvider ?? TimeProvider.System;
        _maxConnections = options.MaxConnections;
        _store = new HistoryStore(new HistoryStoreOptions
        {
            FilePath = options.FilePath,
            Tiers = options.Tiers,
            MaxFileBytes = options.MaxFileBytes,
            TimeProvider = options.TimeProvider,
        });
        _retention = Retention(_store.Tiers);

        // Like the process names: persisted only when the traffic history is, so a second HELM that fell back to
        // memory does not overwrite the first one's log.
        if (options.FilePath is not null && _store.FileBytes > 0)
        {
            _logPath = NetworkActivityOptions.LogPath(Path.GetFullPath(options.FilePath));
            Load();
        }
    }

    /// <summary>Whether the latest scan measured per-application traffic.</summary>
    public bool MeasuresTraffic => _measures;

    /// <summary>Tiers of the traffic history, finest first.</summary>
    public IReadOnlyList<HistoryTier> Tiers => _store.Tiers;

    /// <summary>Size of the traffic history file in bytes; 0 in memory.</summary>
    public long FileBytes => _store.FileBytes;

    /// <summary>Latest problem worth showing (connections not listable, a file not usable), or null.</summary>
    public string? Diagnostic => _diagnostic ?? _fileDiagnostic ?? _store.Diagnostic;

    /// <summary>
    /// Per-process rates older than this are not used for traffic (the process list is not read often enough then).
    /// Default 90 s. Thread-safe.
    /// </summary>
    public TimeSpan MaxProcessAge
    {
        get => TimeSpan.FromTicks(Interlocked.Read(ref _maxProcessAgeTicks));
        set => Interlocked.Exchange(ref _maxProcessAgeTicks, Math.Max(0, value.Ticks));
    }

    /// <summary>
    /// Longest time between two scans that the traffic history fills in (see the remarks); a longer pause (the
    /// machine slept, scanning was off) stays a gap. Default 5 minutes. Thread-safe.
    /// </summary>
    public TimeSpan MaxScanGap
    {
        get => TimeSpan.FromTicks(Interlocked.Read(ref _maxScanGapTicks));
        set => Interlocked.Exchange(ref _maxScanGapTicks, Math.Max(0, value.Ticks));
    }

    /// <summary>
    /// The sockets of the latest successful listing when it is at most <paramref name="maxAge"/> old, else null. Lets
    /// a caller that wants the current sockets skip a listing of its own. Any thread.
    /// </summary>
    public IReadOnlyList<NetworkConnection>? RecentConnections(TimeSpan maxAge) =>
        _listing is { } listing && _time.GetElapsedTime(listing.Timestamp) <= maxAge ? listing.Connections : null;

    /// <summary>
    /// Lists the sockets once and records what they show (see the remarks). A scan that is still running makes this
    /// call return false at once. Any thread.
    /// </summary>
    public bool Scan()
    {
        if (Interlocked.Exchange(ref _scanning, 1) != 0)
        {
            return false;
        }

        try
        {
            IReadOnlyList<NetworkConnection>? connections = null;
            if (_connections is not null)
            {
                try
                {
                    connections = _connections.GetConnections();
                    _listing = new Listing(connections, _time.GetTimestamp());
                    _diagnostic = null;
                }
#pragma warning disable CA1031 // A platform failure costs this scan's connections, never the recorder.
                catch (Exception ex)
#pragma warning restore CA1031
                {
                    _diagnostic = $"Connections could not be listed: {ex.GetType().Name}: {ex.Message}";
                }
            }

            var snapshot = _processes();
            var now = _time.GetUtcNow();
            bool saveDue;
            lock (_lock)
            {
                if (_disposed)
                {
                    return false;
                }

                ScanLocked(now, connections, snapshot);
                var sinceSave = now - _savedAt;
                saveDue = (_changes != _savedChanges && sinceSave >= SaveInterval) ||
                    (_touched && sinceSave >= LastSeenSaveInterval);
                if (saveDue)
                {
                    _savedAt = now;
                }
            }

            if (saveDue)
            {
                Save();
            }

            return true;
        }
        finally
        {
            Volatile.Write(ref _scanning, 0);
        }
    }

    public IReadOnlyList<AppTraffic> GetApps(DateTimeOffset since)
    {
        var now = _time.GetUtcNow();
        List<(App App, int Connections)> apps;
        lock (_lock)
        {
            var counts = new Dictionary<App, int>(ReferenceEqualityComparer.Instance);
            foreach (var entry in _log.Values)
            {
                if (entry.LastSeen >= since)
                {
                    CollectionsMarshal.GetValueRefOrAddDefault(counts, entry.App, out _)++;
                }
            }

            apps = [.. _apps.Values.Select(app => (app, counts.GetValueOrDefault(app)))];
        }

        var measures = _measures;
        var result = new List<AppTraffic>();
        foreach (var (app, connections) in apps)
        {
            var received = Integrate(app.Received, since, now);
            var sent = Integrate(app.Sent, since, now);
            if (connections == 0 && !(received > 0) && !(sent > 0))
            {
                continue;
            }

            // Measured now but nothing recorded for this application: none. Not measured and nothing recorded: unknown.
            var missing = measures ? 0 : double.NaN;
            result.Add(new AppTraffic(app.Key, app.Name, double.IsNaN(received) ? missing : received,
                double.IsNaN(sent) ? missing : sent, connections));
        }

        result.Sort(static (a, b) =>
        {
            var byBytes = Total(b).CompareTo(Total(a));
            return byBytes != 0 ? byBytes
                : b.Connections != a.Connections ? b.Connections.CompareTo(a.Connections)
                : string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
        });
        return result;

        static double Total(AppTraffic app) =>
            (double.IsNaN(app.ReceivedBytes) ? 0 : app.ReceivedBytes) + (double.IsNaN(app.SentBytes) ? 0 : app.SentBytes);
    }

    public IReadOnlyList<ConnectionLogEntry> GetConnectionLog(DateTimeOffset since, string? appKey = null)
    {
        var result = new List<ConnectionLogEntry>();
        lock (_lock)
        {
            foreach (var entry in _log.Values)
            {
                if (entry.LastSeen < since || (appKey is not null && !string.Equals(entry.App.Key, appKey, StringComparison.Ordinal)))
                {
                    continue;
                }

                result.Add(new ConnectionLogEntry(entry.App.Key, entry.App.Name, entry.Protocol, entry.AddressText,
                    entry.Port, entry.FirstSeen, entry.LastSeen, entry.LastScan == _listedScan));
            }
        }

        result.Sort(static (a, b) => b.LastSeen.CompareTo(a.LastSeen));
        return result;
    }

    public int ReadTraffic(string appKey, TrafficDirection direction, DateTimeOffset oldest, DateTimeOffset newest,
        TimeSpan resolution, Span<HistoryPoint> destination)
    {
        ArgumentNullException.ThrowIfNull(appKey);
        App? app;
        lock (_lock)
        {
            _apps.TryGetValue(appKey, out app);
        }

        return app is null ? 0
            : _store.Read(direction == TrafficDirection.Send ? app.Sent : app.Received, oldest, newest, resolution,
                destination);
    }

    /// <summary>Writes the traffic history and the connection log to disk. Any thread.</summary>
    public void Flush()
    {
        _store.Flush();
        Save();
    }

    /// <summary>Writes the files and closes them. Later scans do nothing; reads return nothing.</summary>
    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }
        }

        Save();
        lock (_lock)
        {
            _disposed = true;
        }

        _store.Dispose();
    }

    // ---- Scan ----------------------------------------------------------------------------------------------------

    private void ScanLocked(DateTimeOffset now, IReadOnlyList<NetworkConnection>? connections, ProcessSnapshot snapshot)
    {
        var scan = ++_scan;
        var processesFresh = now - snapshot.Time <= MaxProcessAge;
        _byPid.Clear();
        if (processesFresh)
        {
            // An old list would put reused pids under the application that had them then: "system" instead.
            foreach (var process in snapshot.Processes)
            {
                _byPid[process.ProcessId] = process;
            }
        }

        var elapsed = _lastScanTime is { } previous ? now - previous : TimeSpan.Zero;
        _lastScanTime = now;
        _sums.Clear();
        var socketBytes = false;
        if (connections is not null)
        {
            _listedScan = scan;
            foreach (var connection in connections)
            {
                var app = AppOf(connection.ProcessId);
                socketBytes |= CountSocket(connection, app, scan, elapsed);
                Log(connection, app, now, scan);
            }

            foreach (var (key, socket) in _sockets)
            {
                if (socket.Scan != scan)
                {
                    _sockets.Remove(key);
                }
            }
        }

        var processTraffic = (snapshot.Fields & ProcessFields.Network) != 0 && processesFresh;
        if (processTraffic)
        {
            // Per-process rates are complete (every process, all protocols): they replace the socket counters.
            _sums.Clear();
            foreach (var process in snapshot.Processes)
            {
                if (!snapshot.Has(process, ProcessFields.Network) || process.Extended is not { } extended)
                {
                    continue;
                }

                ref var sum = ref Sum(process.GroupKey, process.Name);
                Add(ref sum.Received, extended.NetworkReceiveRate);
                Add(ref sum.Sent, extended.NetworkSendRate);
            }
        }
        else if (!socketBytes || elapsed <= TimeSpan.Zero)
        {
            _sums.Clear();
        }

        _measures = processTraffic || socketBytes;
        RecordTraffic(now, elapsed);
        if (now - _expiredAt >= ExpiryInterval)
        {
            _expiredAt = now;
            Expire(now);
        }
    }

    /// <summary>The application of a socket's process: its group in the latest process list, else "system".</summary>
    private App AppOf(int processId)
    {
        if (processId > 0 && _byPid.TryGetValue(processId, out var process))
        {
            return GetOrAddApp(process.GroupKey, ProcessHistory.DisplayName(process.GroupKey, process.Name));
        }

        return GetOrAddApp(SystemAppKey, SystemAppName);
    }

    /// <summary>Adds a socket's byte counters since the previous scan to its application's sum.</summary>
    /// <returns>Whether the socket reports byte counters at all.</returns>
    private bool CountSocket(NetworkConnection connection, App app, long scan, TimeSpan elapsed)
    {
        if (connection.ReceivedBytes is null && connection.SentBytes is null)
        {
            return false;
        }

        if (connection.Remote is { } remote && IPAddress.IsLoopback(remote.Address.IsIPv4MappedToIPv6
                ? remote.Address.MapToIPv4() : remote.Address))
        {
            // Local IPC: measured, but not network traffic.
            return true;
        }

        var key = new SocketKey(connection.Protocol, connection.Local, connection.Remote, connection.ProcessId);
        ref var socket = ref CollectionsMarshal.GetValueRefOrAddDefault(_sockets, key, out var known);
        var received = connection.ReceivedBytes ?? 0;
        var sent = connection.SentBytes ?? 0;
        if (known && elapsed > TimeSpan.Zero)
        {
            var seconds = elapsed.TotalSeconds;
            ref var sum = ref Sum(app.Key, app.Name);
            // A counter that went backwards is a new socket on the same endpoints: no rate this time.
            if (received >= socket.Received)
            {
                Add(ref sum.Received, (received - socket.Received) / seconds);
            }

            if (sent >= socket.Sent)
            {
                Add(ref sum.Sent, (sent - socket.Sent) / seconds);
            }
        }
        else
        {
            // Present now, so the application counts as measured (zero until the next scan gives a delta).
            Sum(app.Key, app.Name);
        }

        socket = new SocketBytes(received, sent, scan);
        return true;
    }

    /// <summary>
    /// Logs one connection. A new entry is a change worth saving soon; an entry that is still open only moves its
    /// last-seen time, which is saved at the slow cadence (see the remarks).
    /// </summary>
    private void Log(NetworkConnection connection, App app, DateTimeOffset now, long scan)
    {
        if (connection.Remote is not { } remote || remote.Port == 0 ||
            connection.State is ConnectionState.Listen or ConnectionState.TimeWait or ConnectionState.Closed)
        {
            return;
        }

        var address = remote.Address.IsIPv4MappedToIPv6 ? remote.Address.MapToIPv4() : remote.Address;
        // Unspecified addresses are no endpoint; loopback is local IPC between programs, not network activity (the
        // live connection list still shows it).
        if (address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any) || address.Equals(IPAddress.None) ||
            IPAddress.IsLoopback(address))
        {
            return;
        }

        ref var entry = ref CollectionsMarshal.GetValueRefOrAddDefault(_log,
            new LogKey(app.Key, connection.Protocol, address, remote.Port), out var exists);
        if (exists)
        {
            entry!.LastSeen = now;
            entry.LastScan = scan;
            _touched = true;
            return;
        }

        entry = new LogEntry(app, connection.Protocol, address, address.ToString(), remote.Port, now, now) { LastScan = scan };
        _changes++;
        if (_log.Count > _maxConnections)
        {
            Evict();
        }
    }

    /// <summary>Drops the entries not seen within the traffic history's reach. Under the lock.</summary>
    private void Expire(DateTimeOffset now)
    {
        var oldest = now - _retention;
        foreach (var (key, entry) in _log)
        {
            // Removing during enumeration is allowed for Dictionary since .NET Core 3.0 and allocates nothing.
            if (entry.LastSeen < oldest)
            {
                _log.Remove(key);
                _changes++;
            }
        }
    }

    /// <summary>How far back the traffic history reaches: its longest tier.</summary>
    private static TimeSpan Retention(IReadOnlyList<HistoryTier> tiers)
    {
        var longest = TimeSpan.Zero;
        foreach (var tier in tiers)
        {
            var span = tier.Resolution * tier.Capacity;
            longest = span > longest ? span : longest;
        }

        return longest;
    }

    /// <summary>Drops the 10 % of the log seen longest ago (at least one entry).</summary>
    private void Evict()
    {
        var drop = Math.Max(1, _log.Count - _maxConnections + (_maxConnections / 10));
        var oldest = _log.OrderBy(static pair => pair.Value.LastSeen).Take(drop).Select(static pair => pair.Key).ToList();
        foreach (var key in oldest)
        {
            _log.Remove(key);
        }
    }

    /// <summary>
    /// Records this scan's rates. They hold for the whole time since the previous scan, so when that is longer than
    /// the finest tier's resolution, each finest bucket in between gets them too (see the remarks).
    /// </summary>
    private void RecordTraffic(DateTimeOffset now, TimeSpan elapsed)
    {
        var count = 0;
        EnsureBuffers(_sums.Count * 2);
        foreach (var (key, sum) in _sums)
        {
            var app = GetOrAddApp(key, sum.Name);
            var received = sum.Received;
            var sent = sum.Sent;
            // Applications that never had traffic get no history (it would only take room from those that did).
            if (!(received > 0) && !(sent > 0) && !_store.Contains(app.Received))
            {
                continue;
            }

            _ids[count] = app.Received;
            _values[count++] = received;
            _ids[count] = app.Sent;
            _values[count++] = sent;
        }

        if (count == 0)
        {
            return;
        }

        var ids = _ids.AsSpan(0, count);
        var values = _values.AsSpan(0, count);
        var resolution = _store.Tiers[0].Resolution;
        if (elapsed > resolution && elapsed <= MaxScanGap)
        {
            for (var time = now - elapsed + resolution; time < now; time += resolution)
            {
                _store.Record(time, ids, values);
            }
        }

        _store.Record(now, ids, values);
    }

    private ref TrafficSum Sum(string key, string name)
    {
        ref var sum = ref CollectionsMarshal.GetValueRefOrAddDefault(_sums, key, out var exists);
        if (!exists)
        {
            sum.Name = name;
        }

        return ref sum;
    }

    /// <summary>Adds a rate; NaN (unknown) leaves the sum as it is, so one unreadable process does not hide the rest.</summary>
    private static void Add(ref double sum, double rate)
    {
        if (double.IsFinite(rate))
        {
            sum += rate;
        }
    }

    private App GetOrAddApp(string key, string name)
    {
        if (_apps.TryGetValue(key, out var app))
        {
            if (!string.Equals(app.Name, name, StringComparison.Ordinal) && name.Length > 0)
            {
                app.Name = name;
                _changes++;
            }

            return app;
        }

        // A hash collision with another key gets a suffixed id.
        var attempt = 0;
        string id;
        while (_keyById.TryGetValue(id = ProcessHistoryGroup.HashId(key, attempt, "net"), out var owner) &&
               !string.Equals(owner, key, StringComparison.Ordinal))
        {
            attempt++;
        }

        app = new App(key, name, id);
        _apps.Add(key, app);
        _keyById[id] = key;
        _changes++;
        return app;
    }

    private void EnsureBuffers(int length)
    {
        if (_ids.Length < length)
        {
            _ids = new SensorId[Math.Max(length, _ids.Length * 2)];
            _values = new double[_ids.Length];
        }
    }

    // ---- Reads ---------------------------------------------------------------------------------------------------

    /// <summary>
    /// Bytes over <c>[since, now]</c> from the rate history: each bucket's average times the part of the bucket in
    /// the range. NaN when there is no data at all.
    /// </summary>
    private double Integrate(SensorId id, DateTimeOffset since, DateTimeOffset now)
    {
        var tiers = _store.Tiers;
        var capacity = 8;
        foreach (var tier in tiers)
        {
            capacity += tier.Capacity;
        }

        var buffer = ArrayPool<HistoryPoint>.Shared.Rent(capacity);
        try
        {
            var count = _store.Read(id, since, now, tiers[0].Resolution, buffer.AsSpan(0, capacity));
            var total = double.NaN;
            for (var i = 0; i < count; i++)
            {
                var point = buffer[i];
                if (point.IsGap)
                {
                    continue;
                }

                // A bucket lasts until the next one starts; the newest (always of the finest tier) until now.
                var end = i + 1 < count ? buffer[i + 1].Time : Min(point.Time + tiers[0].Resolution, now);
                var start = point.Time < since ? since : point.Time;
                var seconds = (end - start).TotalSeconds;
                if (seconds > 0)
                {
                    total = (double.IsNaN(total) ? 0 : total) + (point.Average * seconds);
                }
            }

            return total;
        }
        finally
        {
            ArrayPool<HistoryPoint>.Shared.Return(buffer);
        }

        static DateTimeOffset Min(DateTimeOffset a, DateTimeOffset b) => a < b ? a : b;
    }

    // ---- Files ---------------------------------------------------------------------------------------------------

    private void Save()
    {
        if (_logPath is null)
        {
            return;
        }

        lock (_fileLock)
        {
            byte[] bytes;
            int changes;
            lock (_lock)
            {
                if (_disposed || (_changes == _savedChanges && !_touched))
                {
                    return;
                }

                changes = _changes;
                _touched = false;
                PruneApps();
                var apps = _apps.Values.ToList();
                var index = new Dictionary<App, int>(ReferenceEqualityComparer.Instance);
                var fileApps = new List<NetworkActivityFile.App>(apps.Count);
                foreach (var app in apps)
                {
                    index[app] = fileApps.Count;
                    fileApps.Add(new NetworkActivityFile.App(app.Key, app.Name, app.BaseId));
                }

                var entries = new List<NetworkActivityFile.Entry>(_log.Count);
                foreach (var entry in _log.Values)
                {
                    entries.Add(new NetworkActivityFile.Entry(index[entry.App], entry.Protocol, entry.AddressText,
                        entry.Port, entry.FirstSeen.UtcTicks, entry.LastSeen.UtcTicks));
                }

                bytes = NetworkActivityFile.Encode(fileApps, entries);
            }

            try
            {
                NetworkActivityFile.Save(_logPath, bytes);
                _fileDiagnostic = null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _fileDiagnostic = $"The connection log cannot be saved to {_logPath}: {ex.Message}";
            }

            lock (_lock)
            {
                // Remembered as saved also after a failure: the same content would fail the same way until it changes.
                _savedChanges = changes;
            }
        }
    }

    /// <summary>Forgets applications with neither log entries nor traffic history left. Under the lock.</summary>
    private void PruneApps()
    {
        var used = new HashSet<App>(ReferenceEqualityComparer.Instance);
        foreach (var entry in _log.Values)
        {
            used.Add(entry.App);
        }

        foreach (var (key, app) in _apps)
        {
            if (!used.Contains(app) && !_store.Contains(app.Received) && !_store.Contains(app.Sent) &&
                !_sums.ContainsKey(key))
            {
                _apps.Remove(key);
                _keyById.Remove(app.BaseId);
            }
        }
    }

    private void Load()
    {
        try
        {
            var (apps, entries) = NetworkActivityFile.Load(_logPath!);
            var byIndex = new App[apps.Count];
            for (var i = 0; i < apps.Count; i++)
            {
                var stored = apps[i];
                if (!_apps.TryGetValue(stored.Key, out var app) && !_keyById.ContainsKey(stored.BaseId))
                {
                    app = new App(stored.Key, stored.Name, stored.BaseId);
                    _apps.Add(stored.Key, app);
                    _keyById[stored.BaseId] = stored.Key;
                }

                byIndex[i] = app ?? GetOrAddApp(stored.Key, stored.Name);
            }

            foreach (var stored in entries)
            {
                if (!IPAddress.TryParse(stored.Address, out var address))
                {
                    continue;
                }

                var app = byIndex[stored.App];
                _log.TryAdd(new LogKey(app.Key, stored.Protocol, address, stored.Port), new LogEntry(app,
                    stored.Protocol, address, stored.Address, stored.Port,
                    new DateTimeOffset(stored.FirstSeenUtcTicks, TimeSpan.Zero),
                    new DateTimeOffset(stored.LastSeenUtcTicks, TimeSpan.Zero)) { LastScan = -1 });
            }

            if (_log.Count > _maxConnections)
            {
                Evict();
            }

            _savedChanges = _changes;
            // Entries that expired while HELM was not running leave the file at the next save.
            Expire(_time.GetUtcNow());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            _apps.Clear();
            _keyById.Clear();
            _log.Clear();
            _fileDiagnostic = $"The connection log {_logPath} was not used ({ex.Message}); it is replaced at the next save.";
            // Saved at the next scan even if nothing new happens, so the damaged file does not stay.
            _changes++;
        }
    }

    /// <summary>One successful socket listing and when it was made (<see cref="TimeProvider.GetTimestamp"/>).</summary>
    private sealed record Listing(IReadOnlyList<NetworkConnection> Connections, long Timestamp);

    private readonly record struct LogKey(string App, TransportProtocol Protocol, IPAddress Address, int Port);

    private readonly record struct SocketKey(TransportProtocol Protocol, IPEndPoint Local, IPEndPoint? Remote, int ProcessId);

    private readonly record struct SocketBytes(ulong Received, ulong Sent, long Scan);

    private struct TrafficSum
    {
        public string Name;
        public double Received;
        public double Sent;
    }

    private sealed class App(string key, string name, string baseId)
    {
        public string Key { get; } = key;

        public string Name { get; set; } = name;

        public string BaseId { get; } = baseId;

        public SensorId Received { get; } = new(baseId + "/rx");

        public SensorId Sent { get; } = new(baseId + "/tx");
    }

    private sealed class LogEntry(App app, TransportProtocol protocol, IPAddress address, string addressText, int port,
        DateTimeOffset firstSeen, DateTimeOffset lastSeen)
    {
        public App App { get; } = app;

        public TransportProtocol Protocol { get; } = protocol;

        public IPAddress Address { get; } = address;

        public string AddressText { get; } = addressText;

        public int Port { get; } = port;

        public DateTimeOffset FirstSeen { get; } = firstSeen;

        public DateTimeOffset LastSeen { get; set; } = lastSeen;

        /// <summary>The scan that saw it last; equal to the latest scan while it is open.</summary>
        public long LastScan { get; set; }
    }
}
