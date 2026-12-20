using System.Runtime.InteropServices;
using Helm.Core.History;
using Helm.Core.Sensors;

namespace Helm.Core.Processes;

/// <summary>
/// Per-process history (spec sections 8 and 10): at every process sample the busiest application groups by CPU are
/// recorded with their summed CPU share and private memory, so a past spike can be traced to an application.
/// </summary>
/// <remarks>
/// <para>
/// <b>Storage.</b> A second <see cref="HistoryStore"/> fed through its keyed <see cref="HistoryStore.Record"/>: each
/// group gets two columns, <c>proc/&lt;hash&gt;/cpu</c> and <c>proc/&lt;hash&gt;/memory</c>. The store already provides
/// the tiers, min/avg/max buckets, gaps, the fixed-size memory-mapped file, crash safety and lock-free reads, and its
/// least-recently-used eviction suits applications that come and go. A separate file (rather than more columns in
/// the sensor history) keeps the sensor history's capacity for sensors and lets this file use coarser tiers. Group
/// keys are hashed because they are paths, often longer than a store id; the key → name map is persisted next to the
/// file (<see cref="ProcessHistoryOptions.NamesPath"/>).
/// </para>
/// <para>
/// <b>What is recorded.</b> At most <see cref="TopN"/> groups by CPU; only groups with CPU above zero, and in the
/// background (<see cref="Background"/>) only those above <see cref="BackgroundThresholdPercent"/>. Memory is the
/// sum of private bytes; NaN (not recorded) when the platform does not report private memory.
/// </para>
/// <para>
/// <b>Cost.</b> <see cref="Record"/> reuses its buffers: steady state allocates nothing. A group seen for the first
/// time allocates its ids and name entry, a new map for readers, and marks the name file for saving; the file is
/// written at most once a minute (and on <see cref="Flush"/> / <see cref="Dispose"/>). <see cref="GetTop"/> allocates
/// its result.
/// </para>
/// <para>
/// <b>Threading.</b> <see cref="Record"/> is called by one thread (the sampling thread, from the tracker's
/// <see cref="ProcessTracker.Updated"/>). <see cref="GetTop"/>, <see cref="Read"/>, the settings and
/// <see cref="Flush"/> are safe on any thread.
/// </para>
/// </remarks>
public sealed class ProcessHistory : IProcessHistory, IDisposable
{
    private static readonly TimeSpan NameSaveInterval = TimeSpan.FromMinutes(1);

    private readonly HistoryStore _store;
    private readonly string? _namesPath;
    private readonly Lock _writeLock = new();
    private readonly Lock _settingsLock = new();

    // Writer state, under _writeLock.
    private readonly Dictionary<string, ProcessHistoryGroup> _groups = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _keyById = new(StringComparer.Ordinal);
    private readonly Dictionary<string, GroupSum> _sums = new(StringComparer.Ordinal);
    private string[] _topKeys = [];
    private double[] _topCpu = [];
    private SensorId[] _ids = [];
    private double[] _values = [];
    private ProcessSnapshot? _lastSnapshot;
    private bool _namesDirty;
    private DateTimeOffset _namesSavedAt = DateTimeOffset.MinValue;
    private bool _disposed;

    // Reader-visible state, replaced as a whole.
    private Dictionary<string, ProcessHistoryGroup> _readerGroups;
    private Settings _settings;
    private volatile string? _diagnostic;

    public ProcessHistory(ProcessHistoryOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentOutOfRangeException.ThrowIfNegative(options.TopN);
        _settings = new Settings(true, options.TopN, Math.Max(0, options.BackgroundThresholdPercent), false);
        _store = new HistoryStore(new HistoryStoreOptions
        {
            FilePath = options.FilePath,
            Tiers = options.Tiers,
            MaxFileBytes = options.MaxFileBytes,
            TimeProvider = options.TimeProvider,
        });

        // Names are persisted only when the history itself is: a second HELM instance that fell back to memory must
        // not overwrite the first one's map.
        if (options.FilePath is not null && _store.FileBytes > 0)
        {
            _namesPath = ProcessHistoryOptions.NamesPath(Path.GetFullPath(options.FilePath));
            LoadNames();
        }

        _diagnostic ??= _store.Diagnostic;
        _readerGroups = new Dictionary<string, ProcessHistoryGroup>(_groups, StringComparer.Ordinal);
    }

    /// <summary>Tiers from finest to coarsest.</summary>
    public IReadOnlyList<HistoryTier> Tiers => _store.Tiers;

    /// <summary>Size of the history file in bytes; 0 when kept in memory only.</summary>
    public long FileBytes => _store.FileBytes;

    /// <summary>How many groups fit (two store columns each).</summary>
    public int GroupCapacity => _store.SensorCapacity / 2;

    /// <summary>Latest problem worth showing (file unusable or recovered, names not saved), or null.</summary>
    public string? Diagnostic => _diagnostic ?? _store.Diagnostic;

    /// <summary>Whether anything is recorded (settings: per-process history on/off). Thread-safe.</summary>
    public bool Enabled
    {
        get => Volatile.Read(ref _settings).Enabled;
        set => Update(s => s with { Enabled = value });
    }

    /// <summary>Most groups recorded per sample. Thread-safe.</summary>
    public int TopN
    {
        get => Volatile.Read(ref _settings).TopN;
        set
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            Update(s => s with { TopN = value });
        }
    }

    /// <summary>CPU share (percent of the machine) a group must exceed to be recorded in the background. Thread-safe.</summary>
    public double BackgroundThresholdPercent
    {
        get => Volatile.Read(ref _settings).Threshold;
        set => Update(s => s with { Threshold = double.IsFinite(value) ? Math.Max(0, value) : 0 });
    }

    /// <summary>True while no view shows processes: only groups above the threshold are recorded. Thread-safe.</summary>
    public bool Background
    {
        get => Volatile.Read(ref _settings).Background;
        set => Update(s => s with { Background = value });
    }

    /// <summary>Applies the collection settings in one step. Thread-safe.</summary>
    public void Configure(bool enabled, int topN, double backgroundThresholdPercent, bool background)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(topN);
        var threshold = double.IsFinite(backgroundThresholdPercent) ? Math.Max(0, backgroundThresholdPercent) : 0;
        Update(_ => new Settings(enabled, topN, threshold, background));
    }

    /// <summary>
    /// Records the busiest groups of <paramref name="snapshot"/> at its time. The same snapshot twice is recorded
    /// once. Sampling thread.
    /// </summary>
    public void Record(ProcessSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var settings = Volatile.Read(ref _settings);
        if (!settings.Enabled || settings.TopN == 0)
        {
            return;
        }

        lock (_writeLock)
        {
            if (_disposed || ReferenceEquals(snapshot, _lastSnapshot))
            {
                return;
            }

            _lastSnapshot = snapshot;
            SumGroups(snapshot);
            var count = SelectTop(settings.TopN, settings.Background ? settings.Threshold : 0);
            if (count > 0)
            {
                var memoryKnown = (snapshot.Fields & ProcessFields.PrivateBytes) != 0;
                EnsureBuffers(count * 2);
                var published = false;
                for (var i = 0; i < count; i++)
                {
                    var key = _topKeys[i];
                    ref var sum = ref CollectionsMarshal.GetValueRefOrNullRef(_sums, key);
                    var group = GetOrAddGroup(key, sum.Name, ref published);
                    _ids[2 * i] = group.Cpu;
                    _values[2 * i] = _topCpu[i];
                    _ids[(2 * i) + 1] = group.Memory;
                    // A group with a member whose memory could not be read has no honest sum.
                    _values[(2 * i) + 1] = memoryKnown && !sum.MemoryIncomplete ? sum.Memory : double.NaN;
                }

                _store.Record(snapshot.Time, _ids.AsSpan(0, count * 2), _values.AsSpan(0, count * 2));
                if (published)
                {
                    Volatile.Write(ref _readerGroups, new Dictionary<string, ProcessHistoryGroup>(_groups,
                        StringComparer.Ordinal));
                }
            }

            if (_namesDirty && snapshot.Time - _namesSavedAt >= NameSaveInterval)
            {
                _namesSavedAt = snapshot.Time;
                SaveNames();
            }
        }
    }

    public IReadOnlyList<ProcessHistoryEntry> GetTop(DateTimeOffset moment, int count)
    {
        if (count <= 0)
        {
            return [];
        }

        var groups = Volatile.Read(ref _readerGroups);
        if (groups.Count == 0)
        {
            return [];
        }

        // Finest tier first: the bucket of the first tier in which any group has data. A process sample every 30 s
        // (background) leaves most 10 s buckets empty, so the moment then falls to the coarser bucket around it.
        Span<HistoryPoint> point = stackalloc HistoryPoint[1];
        var tiers = _store.Tiers;
        List<ProcessHistoryEntry>? found = null;
        for (var t = 0; t < tiers.Count && found is null; t++)
        {
            var resolution = tiers[t].Resolution;
            foreach (var group in groups.Values)
            {
                var cpu = ValueAt(group.Cpu, moment, resolution, point);
                if (double.IsNaN(cpu))
                {
                    continue;
                }

                found ??= [];
                found.Add(new ProcessHistoryEntry(group.GroupKey, group.Name, cpu,
                    ValueAt(group.Memory, moment, resolution, point)));
            }
        }

        if (found is null)
        {
            return [];
        }

        found.Sort(static (a, b) => b.CpuPercent.CompareTo(a.CpuPercent));
        if (found.Count > count)
        {
            found.RemoveRange(count, found.Count - count);
        }

        return found;
    }

    public int Read(string groupKey, ProcessMetric metric, DateTimeOffset oldest, DateTimeOffset newest,
        TimeSpan resolution, Span<HistoryPoint> destination)
    {
        ArgumentNullException.ThrowIfNull(groupKey);
        return Volatile.Read(ref _readerGroups).TryGetValue(groupKey, out var group)
            ? _store.Read(group.IdOf(metric), oldest, newest, resolution, destination)
            : 0;
    }

    /// <summary>Writes the history file and the name map to disk. Any thread.</summary>
    public void Flush()
    {
        lock (_writeLock)
        {
            if (_disposed)
            {
                return;
            }

            _store.Flush();
            if (_namesDirty)
            {
                SaveNames();
            }
        }
    }

    /// <summary>Flushes and closes the files. Later records do nothing; reads return nothing.</summary>
    public void Dispose()
    {
        lock (_writeLock)
        {
            if (_disposed)
            {
                return;
            }

            if (_namesDirty)
            {
                SaveNames();
            }

            _disposed = true;
        }

        _store.Dispose();
    }

    /// <summary>Average of the bucket containing <paramref name="moment"/>, or NaN for a gap.</summary>
    /// <remarks>The store reads nothing after it was disposed, so no disposal check is needed here.</remarks>
    private double ValueAt(SensorId id, DateTimeOffset moment, TimeSpan resolution, Span<HistoryPoint> point) =>
        _store.Read(id, moment, moment, resolution, point) > 0 && !point[0].IsGap ? point[0].Average : double.NaN;

    private void Update(Func<Settings, Settings> change)
    {
        lock (_settingsLock)
        {
            Volatile.Write(ref _settings, change(_settings));
        }
    }

    /// <summary>Sums CPU and memory per group into <see cref="_sums"/>, reusing its capacity.</summary>
    private void SumGroups(ProcessSnapshot snapshot)
    {
        _sums.Clear();
        var processes = snapshot.Processes;
        for (var i = 0; i < processes.Count; i++)
        {
            var process = processes[i];
            ref var sum = ref CollectionsMarshal.GetValueRefOrAddDefault(_sums, process.GroupKey, out var exists);
            if (!exists)
            {
                sum.Name = process.Name;
                sum.Cpu = double.NaN;
            }

            if (!double.IsNaN(process.CpuPercent))
            {
                sum.Cpu = double.IsNaN(sum.Cpu) ? process.CpuPercent : sum.Cpu + process.CpuPercent;
            }

            if (process.Has(ProcessFields.PrivateBytes))
            {
                sum.Memory += process.PrivateBytes;
            }
            else
            {
                sum.MemoryIncomplete = true;
            }
        }
    }

    /// <summary>The <paramref name="topN"/> groups with the most CPU above <paramref name="threshold"/>, highest first.</summary>
    private int SelectTop(int topN, double threshold)
    {
        if (_topKeys.Length != topN)
        {
            _topKeys = new string[topN];
            _topCpu = new double[topN];
        }

        var count = 0;
        foreach (var (key, sum) in _sums)
        {
            var cpu = sum.Cpu;
            if (!(cpu > threshold) || (count == topN && cpu <= _topCpu[count - 1]))
            {
                continue;
            }

            // Insertion into the small sorted array: N is about 10, so this beats sorting all groups.
            var at = count < topN ? count++ : count - 1;
            while (at > 0 && _topCpu[at - 1] < cpu)
            {
                _topKeys[at] = _topKeys[at - 1];
                _topCpu[at] = _topCpu[at - 1];
                at--;
            }

            _topKeys[at] = key;
            _topCpu[at] = cpu;
        }

        return count;
    }

    private void EnsureBuffers(int length)
    {
        if (_ids.Length < length)
        {
            _ids = new SensorId[length];
            _values = new double[length];
        }
    }

    private ProcessHistoryGroup GetOrAddGroup(string key, string name, ref bool published)
    {
        if (_groups.TryGetValue(key, out var group))
        {
            return group;
        }

        // A hash collision with another key gets a suffixed id.
        var attempt = 0;
        string id;
        while (_keyById.TryGetValue(id = ProcessHistoryGroup.HashId(key, attempt), out var owner) &&
               !string.Equals(owner, key, StringComparison.Ordinal))
        {
            attempt++;
        }

        group = new ProcessHistoryGroup(key, DisplayName(key, name), id);
        _groups.Add(key, group);
        _keyById[id] = key;
        _namesDirty = true;
        published = true;
        return group;
    }

    /// <summary>A process whose name was not readable has an empty name; the group key then says which one it was.</summary>
    internal static string DisplayName(string key, string name)
    {
        if (name.Length > 0)
        {
            return name;
        }

        var separator = key.LastIndexOfAny(['/', '\\']);
        return separator >= 0 && separator < key.Length - 1 ? key[(separator + 1)..] : key.TrimStart('\0');
    }

    private void LoadNames()
    {
        var groups = ProcessHistoryNames.Load(_namesPath!, out var problem);
        if (groups is null)
        {
            _diagnostic = $"Process names in '{_namesPath}' could not be read ({problem}); processes recorded before " +
                "are kept but cannot be named.";
            return;
        }

        foreach (var group in groups)
        {
            // Groups whose columns were evicted (or a history file that was started over) are forgotten.
            if (!_store.Contains(group.Cpu) && !_store.Contains(group.Memory))
            {
                _namesDirty = true;
                continue;
            }

            if (_groups.TryAdd(group.GroupKey, group))
            {
                _keyById[group.BaseId] = group.GroupKey;
            }
        }
    }

    /// <summary>Saves the map without the groups the store has evicted since. Under the write lock.</summary>
    private void SaveNames()
    {
        _namesDirty = false;
        var evicted = false;
        foreach (var (key, group) in _groups)
        {
            if (!_store.Contains(group.Cpu) && !_store.Contains(group.Memory))
            {
                _groups.Remove(key);
                _keyById.Remove(group.BaseId);
                evicted = true;
            }
        }

        if (evicted)
        {
            Volatile.Write(ref _readerGroups, new Dictionary<string, ProcessHistoryGroup>(_groups,
                StringComparer.Ordinal));
        }

        if (_namesPath is not null && ProcessHistoryNames.Save(_namesPath, _groups.Values) is { } failure)
        {
            _diagnostic = failure;
        }
    }

    private struct GroupSum
    {
        public string Name;
        public double Cpu;
        public double Memory;
        public bool MemoryIncomplete;
    }

    private sealed record Settings(bool Enabled, int TopN, double Threshold, bool Background);
}
