using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using Helm.Core.Sensors;

namespace Helm.Core.History;

/// <summary>
/// Tiered sensor history (spec section 5): every tier keeps min, average and max per bucket and sensor. Fed as a
/// sink on the sampling thread, read by the UI on any thread. With <see cref="HistoryStoreOptions.FilePath"/> it lives
/// in one fixed-size memory-mapped file, so history survives restarts; otherwise in native memory of the same layout.
/// </summary>
/// <remarks>
/// <para>
/// <b>Addressing.</b> A bucket's number is <c>floor(time / resolution)</c>; its ring slot is
/// <c>number % capacity</c>, and the slot stores the number. A slot whose stored number differs is simply not
/// that bucket, so time HELM was not running reads as a gap without anything being cleared.
/// </para>
/// <para>
/// <b>Sensors.</b> Keyed by <see cref="SensorId"/>. A sensor gets a column (its fixed region) when it first
/// delivers a value, and keeps it across catalog changes and restarts. When every column is taken, the column of
/// the sensor that is not in the current catalog and was updated longest ago is evicted (its history is dropped);
/// when every column belongs to a sensor of the current catalog, the new sensor is not recorded and
/// <see cref="Diagnostic"/> says so. Ids longer than 252 UTF-8 bytes are not recorded either.
/// </para>
/// <para>
/// <b>Keyed samples.</b> <see cref="Record"/> writes values for ids the caller chooses instead of a sensor catalog
/// (per-process history: ids such as <c>proc/&lt;hash&gt;/cpu</c>). Such columns never count as "in the current
/// catalog", so when the store is full the one updated longest ago is evicted (least recently used), except columns
/// written by the same call.
/// </para>
/// <para>
/// <b>Threading.</b> <see cref="OnSample"/> is called by one thread at a time (the sampling thread) and allocates
/// nothing unless a sensor is new or the catalog changed. Readers never take a lock and never block the writer: a
/// store-wide sequence counter (seqlock) is odd while a tick is written; a reader that overlapped a write retries.
/// <see cref="Read"/>, <see cref="GetRange"/>, <see cref="Contains"/> and <see cref="Flush"/> are safe on any
/// thread, also concurrently with <see cref="Dispose"/> (they then return nothing).
/// </para>
/// <para>
/// <b>Disk writes.</b> The bucket a tier is filling is kept in a small write-back buffer and written into the file
/// once, when the tier moves on to its next bucket (or on <see cref="Flush"/> and <see cref="Dispose"/>), and only the
/// entries that changed. A 2-minute bucket therefore dirties its page of the file once instead of at every tick, which
/// the OS would write back several times. Readers see the buffered bucket as if it were in the file. With
/// <see cref="MinimumResolution"/> (set to the background sampling interval), tiers finer than the sampling interval
/// are not written by <see cref="OnSample"/>: at one sample per 10 s a 1 s tier would only hold one bucket in ten,
/// each on a page of its own (measured on Linux: about 356 MiB of writes per day for 96 sensors before both changes).
/// A crash loses at most the buffered buckets (the last bucket of each tier).
/// </para>
/// <para>
/// Values that are NaN or infinite are not counted. A wall clock that jumps backwards overwrites the slots it
/// reuses.
/// </para>
/// </remarks>
public sealed unsafe class HistoryStore : IHistoryReader, ISampleSink, IDisposable
{
    /// <summary>Most tiers a store supports.</summary>
    public const int MaxTiers = HistoryLayout.MaxTiers;

    private const int Unassigned = -1;
    private const int Refused = -2;

    private readonly HistoryLayout _layout;
    private readonly TimeProvider _time;
    private readonly MemoryMappedFile? _map;
    private readonly MemoryMappedViewAccessor? _view;
    private readonly byte* _base;

    // Writer state: touched by the sampling thread only (and the constructor).
    private readonly Dictionary<SensorId, int> _columnsById = [];
    private readonly SensorId?[] _idByColumn;
    private readonly long[] _lastSampleTicks;
    private readonly bool[] _live;
    private SensorCatalog? _catalog;
    private int[] _columnByIndex = [];
    private bool _directoryChanged;
    private int _refusedCount;

    // Write-back buffer: per tier, the bucket number being filled and every column's bucket for it. Changed inside a
    // write (seqlock), under _writeLock; read by readers inside their seqlock read.
    private readonly Lock _writeLock = new();
    private readonly HistoryBucket[][] _pending;
    private readonly long[] _pendingNumber;
    private long _minimumResolutionTicks;
    private long _bucketWrites;

    // Reader-visible state. _readerColumns is immutable once published and is replaced inside a write.
    private Dictionary<SensorId, int> _readerColumns;
    private int _sequence;
    private int _users;
    private int _disposed;
    private volatile string? _diagnostic;

    public HistoryStore(HistoryStoreOptions options)
    {
        _layout = HistoryLayout.Create(options);
        _time = options.TimeProvider ?? TimeProvider.System;
        Tiers = Array.AsReadOnly(_layout.Tiers);
        _idByColumn = new SensorId?[_layout.SensorCapacity];
        _lastSampleTicks = new long[_layout.SensorCapacity];
        _live = new bool[_layout.SensorCapacity];
        _pending = new HistoryBucket[_layout.Tiers.Length][];
        _pendingNumber = new long[_layout.Tiers.Length];
        for (var t = 0; t < _pending.Length; t++)
        {
            _pending[t] = new HistoryBucket[_layout.SensorCapacity];
            _pendingNumber[t] = -1;
        }

        HistoryFile.Opened? opened = null;
        if (options.FilePath is not null)
        {
            opened = HistoryFile.Open(options.FilePath, _layout, out var diagnostic);
            _diagnostic = diagnostic;
        }

        if (opened is not null)
        {
            try
            {
                _map = opened.Map;
                _view = _map.CreateViewAccessor(0, _layout.TotalBytes, MemoryMappedFileAccess.ReadWrite);
                byte* pointer = null;
                _view.SafeMemoryMappedViewHandle.AcquirePointer(ref pointer);
                _base = pointer + _view.PointerOffset;
            }
            catch
            {
                _view?.Dispose();
                _map?.Dispose();
                throw;
            }

            FileBytes = _layout.TotalBytes;
            if (opened.Fresh)
            {
                _layout.WriteHeader(new Span<byte>(_base, HistoryLayout.HeaderBytes));
                _view.Flush();
            }
            else
            {
                opened.Directory.CopyTo(_idByColumn, 0);
            }
        }
        else
        {
            _base = (byte*)NativeMemory.AllocZeroed((nuint)_layout.TotalBytes);
            _layout.WriteHeader(new Span<byte>(_base, HistoryLayout.HeaderBytes));
        }

        for (var column = 0; column < _idByColumn.Length; column++)
        {
            if (_idByColumn[column] is { } id)
            {
                _columnsById.Add(id, column);
            }
        }

        InitializeLastSampleTicks();
        _readerColumns = new Dictionary<SensorId, int>(_columnsById);
    }

    public IReadOnlyList<HistoryTier> Tiers { get; }

    /// <summary>Size of the history file in bytes; 0 when history is kept in memory only.</summary>
    public long FileBytes { get; }

    /// <summary>How many sensors the store keeps, derived from <see cref="HistoryStoreOptions.MaxFileBytes"/>.</summary>
    public int SensorCapacity => _layout.SensorCapacity;

    /// <summary>
    /// Latest problem worth showing to the user (file unusable, file recovered, sensors not recorded), or null.
    /// </summary>
    public string? Diagnostic => _diagnostic;

    /// <summary>Bucket entries written into the file (or its in-memory image) so far: tests of the write-back buffer.</summary>
    internal long BucketWrites => Interlocked.Read(ref _bucketWrites);

    /// <summary>
    /// Tiers with a finer resolution than this are not written by <see cref="OnSample"/> (see the remarks); zero (the
    /// default) writes every tier. The collector sets its background sampling interval here while no window is open.
    /// The finest tier is always written when every tier is finer. Any thread; takes effect at the next sample.
    /// </summary>
    public TimeSpan MinimumResolution
    {
        get => TimeSpan.FromTicks(Volatile.Read(ref _minimumResolutionTicks));
        set => Volatile.Write(ref _minimumResolutionTicks, Math.Max(0, value.Ticks));
    }

    /// <summary>Records one frame. Sampling thread only.</summary>
    public void OnSample(in SampleFrame frame)
    {
        if (!Enter())
        {
            return;
        }

        try
        {
            lock (_writeLock)
            {
                if (!ReferenceEquals(frame.Catalog, _catalog))
                {
                    Remap(frame.Catalog);
                }

                var ticks = frame.Time.UtcTicks - HistoryLayout.EpochTicks;
                if (ticks < 0)
                {
                    return;
                }

                // Bucket number of every tier, computed once per tick rather than per sensor.
                var tierCount = _layout.Tiers.Length;
                Span<uint> keys = stackalloc uint[HistoryLayout.MaxTiers];
                if (!ComputeKeys(ticks, keys))
                {
                    return;
                }

                var firstTier = FirstWrittenTier();
                var values = frame.Values;
                var columns = _columnByIndex;
                BeginWrite();
                try
                {
                    StartBuckets(firstTier, tierCount, keys);
                    for (var i = 0; i < values.Length && i < columns.Length; i++)
                    {
                        var value = values[i];
                        if (!double.IsFinite(value))
                        {
                            continue;
                        }

                        var column = columns[i];
                        if (column < 0)
                        {
                            if (column == Refused || (column = Assign(i, ticks)) < 0)
                            {
                                continue;
                            }
                        }

                        AddToColumn(column, firstTier, tierCount, keys, value);
                        _lastSampleTicks[column] = ticks;
                    }

                    PublishDirectory();
                }
                finally
                {
                    EndWrite();
                }
            }
        }
        finally
        {
            Exit();
        }
    }

    /// <summary>
    /// Records one sample per id at <paramref name="time"/>, for stores keyed by the caller rather than by a sensor
    /// catalog (see the remarks). Same thread rule as <see cref="OnSample"/>: one writer at a time, never concurrently
    /// with it. Allocates nothing unless an id is new (its column and directory entry). Values that are NaN or
    /// infinite are skipped.
    /// </summary>
    /// <exception cref="ArgumentException"><paramref name="ids"/> and <paramref name="values"/> differ in length.</exception>
    public void Record(DateTimeOffset time, ReadOnlySpan<SensorId> ids, ReadOnlySpan<double> values)
    {
        if (ids.Length != values.Length)
        {
            throw new ArgumentException("Every id needs exactly one value.", nameof(values));
        }

        if (!Enter())
        {
            return;
        }

        try
        {
            lock (_writeLock)
            {
                var ticks = time.UtcTicks - HistoryLayout.EpochTicks;
                var tierCount = _layout.Tiers.Length;
                Span<uint> keys = stackalloc uint[HistoryLayout.MaxTiers];
                if (ticks < 0 || !ComputeKeys(ticks, keys))
                {
                    return;
                }

                BeginWrite();
                try
                {
                    StartBuckets(0, tierCount, keys);
                    for (var i = 0; i < ids.Length; i++)
                    {
                        var value = values[i];
                        if (!double.IsFinite(value))
                        {
                            continue;
                        }

                        // Columns written earlier in this call carry this tick, so they are never chosen for eviction.
                        if (!_columnsById.TryGetValue(ids[i], out var column) &&
                            (column = AssignColumn(ids[i], ticks, protectFrom: ticks)) < 0)
                        {
                            continue;
                        }

                        AddToColumn(column, 0, tierCount, keys, value);
                        _lastSampleTicks[column] = ticks;
                    }

                    PublishDirectory();
                }
                finally
                {
                    EndWrite();
                }
            }
        }
        finally
        {
            Exit();
        }
    }

    public int Read(SensorId sensor, DateTimeOffset oldest, DateTimeOffset newest, TimeSpan resolution,
        Span<HistoryPoint> destination)
    {
        if (newest < oldest || destination.IsEmpty || !Enter())
        {
            return 0;
        }

        try
        {
            var now = _time.GetUtcNow().UtcTicks - HistoryLayout.EpochTicks;
            var from = oldest.UtcTicks - HistoryLayout.EpochTicks;
            var to = newest.UtcTicks - HistoryLayout.EpochTicks;

            // Segments depend only on the clock and the tiers, so they are computed outside the retry loop.
            Span<long> segmentLow = stackalloc long[HistoryLayout.MaxTiers];
            Span<long> segmentHigh = stackalloc long[HistoryLayout.MaxTiers];
            var first = HistorySegments.FirstTier(_layout.ResolutionTicks, resolution);
            HistorySegments.Compute(_layout.ResolutionTicks, _layout.TierCapacity, first, now, segmentLow, segmentHigh);

            var spin = new SpinWait();
            while (true)
            {
                var sequence = BeginRead();
                var written = 0;
                if (Volatile.Read(ref _readerColumns).TryGetValue(sensor, out var column))
                {
                    // Oldest first: coarse segments hold the older data.
                    for (var t = _layout.Tiers.Length - 1; t >= first && written < destination.Length; t--)
                    {
                        written += ReadSegment(column, t, segmentLow[t], segmentHigh[t], from, to,
                            destination[written..]);
                    }
                }

                if (EndRead(sequence))
                {
                    return written;
                }

                spin.SpinOnce();
            }
        }
        finally
        {
            Exit();
        }
    }

    public (DateTimeOffset Oldest, DateTimeOffset Newest)? GetRange(SensorId sensor)
    {
        if (!Enter())
        {
            return null;
        }

        try
        {
            var now = _time.GetUtcNow().UtcTicks - HistoryLayout.EpochTicks;
            var spin = new SpinWait();
            while (true)
            {
                var sequence = BeginRead();
                var oldest = long.MaxValue;
                var newest = long.MinValue;
                if (Volatile.Read(ref _readerColumns).TryGetValue(sensor, out var column))
                {
                    for (var t = 0; t < _layout.Tiers.Length; t++)
                    {
                        var resolution = _layout.ResolutionTicks[t];
                        var current = FloorDiv(now, resolution);
                        var start = Math.Max(0, current - _layout.TierCapacity[t] + 1);
                        for (var number = start; number <= current && number <= uint.MaxValue; number++)
                        {
                            if (TryGetBucket(column, t, number, out _))
                            {
                                oldest = Math.Min(oldest, number * resolution);
                                newest = Math.Max(newest, number * resolution);
                            }
                        }
                    }
                }

                if (EndRead(sequence))
                {
                    return oldest == long.MaxValue ? null : (ToTime(oldest), ToTime(newest));
                }

                spin.SpinOnce();
            }
        }
        finally
        {
            Exit();
        }
    }

    public bool Contains(SensorId sensor)
    {
        if (!Enter())
        {
            return false;
        }

        try
        {
            // The published directory is replaced as a whole, so one volatile read is consistent on its own.
            return Volatile.Read(ref _readerColumns).ContainsKey(sensor);
        }
        finally
        {
            Exit();
        }
    }

    /// <summary>
    /// Writes the buckets still being filled into the file and the file's dirty pages to disk. No-op in memory. Any
    /// thread.
    /// </summary>
    public void Flush()
    {
        if (!Enter())
        {
            return;
        }

        try
        {
            WritePendingToFile();
            _view?.Flush();
        }
        finally
        {
            Exit();
        }
    }

    /// <summary>Flushes and closes the file. Waits for reads and a write in progress to finish.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        var spin = new SpinWait();
        while (Volatile.Read(ref _users) != 0)
        {
            spin.SpinOnce();
        }

        GC.SuppressFinalize(this);
        if (_view is null)
        {
            NativeMemory.Free(_base);
            return;
        }

        try
        {
            WritePendingToFile();
            _view.Flush();
        }
        finally
        {
            _view.SafeMemoryMappedViewHandle.ReleasePointer();
            _view.Dispose();
            _map!.Dispose();
        }
    }

    /// <summary>
    /// Frees the native buffer of an in-memory store that was never disposed. A file-backed store needs nothing
    /// here: its mapping is released with the process.
    /// </summary>
    ~HistoryStore()
    {
        if (_view is null && Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            NativeMemory.Free(_base);
        }
    }

    // ---- Writer ----------------------------------------------------------------------------------------------

    private static void Add(ref HistoryBucket bucket, uint key, double value)
    {
        var sample = (float)value;
        if (bucket.Count == 0 || bucket.Key != key)
        {
            // Count is cleared first and set last, so a torn write (crash) leaves an empty slot, not a mixed one.
            bucket.Count = 0;
            bucket.Min = sample;
            bucket.Max = sample;
            bucket.Average = sample;
            bucket.Key = key;
            bucket.Count = 1;
            return;
        }

        var count = bucket.Count + 1;
        var min = Math.Min(bucket.Min, sample);
        var max = Math.Max(bucket.Max, sample);
        bucket.Min = min;
        bucket.Max = max;

        // Running mean in double, stored as float. The clamp absorbs float rounding so min <= average <= max holds.
        var average = bucket.Average + ((value - bucket.Average) / count);
        bucket.Average = Math.Min(Math.Max((float)average, min), max);
        bucket.Count = count;
    }

    private void Remap(SensorCatalog catalog)
    {
        _catalog = catalog;
        var sensors = catalog.Sensors;
        _columnByIndex = new int[sensors.Count];
        Array.Clear(_live);
        for (var i = 0; i < sensors.Count; i++)
        {
            if (_columnsById.TryGetValue(sensors[i].Id, out var column))
            {
                _columnByIndex[i] = column;
                _live[column] = true;
            }
            else
            {
                _columnByIndex[i] = Unassigned;
            }
        }
    }

    /// <summary>Gives the sensor at <paramref name="index"/> a column, evicting if needed. Inside a write.</summary>
    private int Assign(int index, long ticks)
    {
        var column = AssignColumn(_catalog!.Sensors[index].Id, ticks, protectFrom: long.MaxValue);
        if (column < 0)
        {
            _columnByIndex[index] = Refused;
            return Refused;
        }

        _live[column] = true;
        _columnByIndex[index] = column;
        return column;
    }

    /// <summary>
    /// Gives <paramref name="id"/> a column, evicting if needed; a column last written at or after
    /// <paramref name="protectFrom"/> is never evicted. Inside a write.
    /// </summary>
    /// <returns>The column, or <see cref="Refused"/> with <see cref="Diagnostic"/> set.</returns>
    private int AssignColumn(SensorId id, long ticks, long protectFrom)
    {
        if (!HistoryLayout.FitsEntry(id))
        {
            return Refuse($"Sensor id '{id}' is longer than {HistoryLayout.MaxIdBytes} bytes; it is not recorded.");
        }

        var column = FindColumn(protectFrom);
        if (column < 0)
        {
            return Refuse($"History is full ({_layout.SensorCapacity} sensors, all in use): " +
                $"'{id}' and {_refusedCount} other sensor(s) are not recorded. Raise the history size cap to keep them.");
        }

        if (_idByColumn[column] is { } evicted)
        {
            _columnsById.Remove(evicted);
        }

        // Old buckets are cleared before the entry names the new owner, so the new sensor never shows them.
        ClearColumn(column);
        HistoryLayout.WriteEntry(DirectoryEntry(column), id);
        _idByColumn[column] = id;
        _columnsById.Add(id, column);
        _lastSampleTicks[column] = ticks;
        _directoryChanged = true;
        return column;
    }

    private int Refuse(string diagnostic)
    {
        _diagnostic = diagnostic;
        _refusedCount++;
        return Refused;
    }

    /// <summary>
    /// A free column, else the one not used by the current catalog that was updated longest ago, before
    /// <paramref name="protectFrom"/>.
    /// </summary>
    private int FindColumn(long protectFrom)
    {
        var victim = -1;
        for (var column = 0; column < _idByColumn.Length; column++)
        {
            if (_idByColumn[column] is null)
            {
                return column;
            }

            if (!_live[column] && _lastSampleTicks[column] < protectFrom &&
                (victim < 0 || _lastSampleTicks[column] < _lastSampleTicks[victim]))
            {
                victim = column;
            }
        }

        return victim;
    }

    /// <summary>Bucket number of every tier for one moment.</summary>
    /// <returns>False when the moment lies beyond the 32-bit bucket numbers.</returns>
    private bool ComputeKeys(long ticks, Span<uint> keys)
    {
        for (var t = 0; t < _layout.Tiers.Length; t++)
        {
            var number = ticks / _layout.ResolutionTicks[t];
            if (number > uint.MaxValue)
            {
                return false;
            }

            keys[t] = (uint)number;
        }

        return true;
    }

    /// <summary>The first tier <see cref="OnSample"/> writes: the finest one not finer than <see cref="MinimumResolution"/>.</summary>
    private int FirstWrittenTier()
    {
        var minimum = Volatile.Read(ref _minimumResolutionTicks);
        for (var t = 0; t < _layout.Tiers.Length; t++)
        {
            if (_layout.ResolutionTicks[t] >= minimum)
            {
                return t;
            }
        }

        return _layout.Tiers.Length - 1;
    }

    /// <summary>
    /// Makes the write-back buffer of every tier hold bucket <paramref name="keys"/>[t]: a tier that moved on writes
    /// its finished bucket into the file and starts from what the file has for the new one. Inside a write.
    /// </summary>
    private void StartBuckets(int firstTier, int tierCount, ReadOnlySpan<uint> keys)
    {
        for (var t = firstTier; t < tierCount; t++)
        {
            if (_pendingNumber[t] == keys[t])
            {
                continue;
            }

            WritePending(t);
            // The file may hold part of this bucket already (written before a restart, or by Flush).
            new ReadOnlySpan<HistoryBucket>(RowPointer(t, keys[t]), _layout.SensorCapacity).CopyTo(_pending[t]);
            _pendingNumber[t] = keys[t];
        }
    }

    private void AddToColumn(int column, int firstTier, int tierCount, ReadOnlySpan<uint> keys, double value)
    {
        for (var t = firstTier; t < tierCount; t++)
        {
            Add(ref _pending[t][column], keys[t], value);
        }
    }

    /// <summary>
    /// Writes tier <paramref name="tier"/>'s buffered bucket into its row of the file: only entries that hold this
    /// bucket and differ from the file, so untouched pages stay clean. Inside a write.
    /// </summary>
    private void WritePending(int tier)
    {
        var number = _pendingNumber[tier];
        if (number < 0)
        {
            return;
        }

        var row = (HistoryBucket*)RowPointer(tier, number);
        var pending = _pending[tier];
        for (var column = 0; column < pending.Length; column++)
        {
            ref readonly var bucket = ref pending[column];
            if (bucket.Count != 0 && bucket.Key == (uint)number && !Same(row[column], bucket))
            {
                row[column] = bucket;
                _bucketWrites++;
            }
        }
    }

    /// <summary>Writes every buffered bucket into the file, keeping it buffered. Any thread.</summary>
    private void WritePendingToFile()
    {
        lock (_writeLock)
        {
            BeginWrite();
            try
            {
                for (var t = 0; t < _pending.Length; t++)
                {
                    WritePending(t);
                }
            }
            finally
            {
                EndWrite();
            }
        }
    }

    private static bool Same(in HistoryBucket a, in HistoryBucket b) =>
        a.Key == b.Key && a.Count == b.Count && a.Min.Equals(b.Min) && a.Average.Equals(b.Average) && a.Max.Equals(b.Max);

    /// <summary>Publishes the column directory to readers after it changed. Inside a write.</summary>
    private void PublishDirectory()
    {
        if (_directoryChanged)
        {
            _directoryChanged = false;
            Volatile.Write(ref _readerColumns, new Dictionary<SensorId, int>(_columnsById));
        }
    }

    private void ClearColumn(int column)
    {
        var offset = (nint)column * HistoryLayout.BucketBytes;
        for (var t = 0; t < _layout.Tiers.Length; t++)
        {
            _pending[t][column] = default;
            for (var slot = 0; slot < _layout.TierCapacity[t]; slot++)
            {
                *(HistoryBucket*)(_base + _layout.TierOffset[t] + (slot * _layout.RowBytes) + offset) = default;
            }
        }
    }

    /// <summary>
    /// Eviction order after a restart: start of the newest bucket with data over all tiers. The finest tier gives the
    /// latest start; bucket ends would tie on the coarse tiers.
    /// </summary>
    private void InitializeLastSampleTicks()
    {
        Array.Fill(_lastSampleTicks, long.MinValue);
        for (var t = 0; t < _layout.Tiers.Length; t++)
        {
            for (var slot = 0; slot < _layout.TierCapacity[t]; slot++)
            {
                var row = (HistoryBucket*)(_base + _layout.TierOffset[t] + (slot * _layout.RowBytes));
                for (var column = 0; column < _idByColumn.Length; column++)
                {
                    if (_idByColumn[column] is not null && row[column].Count != 0)
                    {
                        var start = row[column].Key * _layout.ResolutionTicks[t];
                        _lastSampleTicks[column] = Math.Max(_lastSampleTicks[column], start);
                    }
                }
            }
        }
    }

    private Span<byte> DirectoryEntry(int column) => new(
        _base + HistoryLayout.DirectoryOffset + ((long)column * HistoryLayout.DirectoryEntryBytes),
        HistoryLayout.DirectoryEntryBytes);

    private void BeginWrite() => Interlocked.Increment(ref _sequence);

    private void EndWrite() => Interlocked.Increment(ref _sequence);

    // ---- Reader ----------------------------------------------------------------------------------------------

    private int BeginRead()
    {
        var spin = new SpinWait();
        while (true)
        {
            var sequence = Volatile.Read(ref _sequence);
            if ((sequence & 1) == 0)
            {
                return sequence;
            }

            spin.SpinOnce();
        }
    }

    private bool EndRead(int sequence)
    {
        // Full fence: the data loads above must complete before the counter is read again.
        Interlocked.MemoryBarrier();
        return Volatile.Read(ref _sequence) == sequence;
    }

    private int ReadSegment(int column, int tier, long low, long high, long from, long to,
        Span<HistoryPoint> destination)
    {
        if (low >= high)
        {
            return 0;
        }

        var resolution = _layout.ResolutionTicks[tier];
        var (firstNumber, lastNumber) = HistorySegments.BucketRange(resolution, low, high, from, to);
        var written = 0;
        for (var number = firstNumber; number <= lastNumber && written < destination.Length; number++)
        {
            var time = ToTime(number * resolution);
            destination[written++] = TryGetBucket(column, tier, number, out var bucket)
                ? new HistoryPoint(time, bucket.Min, bucket.Average, bucket.Max)
                : new HistoryPoint(time, double.NaN, double.NaN, double.NaN);
        }

        return written;
    }

    private bool TryGetBucket(int column, int tier, long number, out HistoryBucket bucket)
    {
        // The bucket being filled is in the write-back buffer; the seqlock around every read covers it too.
        bucket = Volatile.Read(ref _pendingNumber[tier]) == number
            ? _pending[tier][column]
            : ((HistoryBucket*)RowPointer(tier, number))[column];
        return bucket.Count != 0 && bucket.Key == (uint)number;
    }

    // ---- Shared ----------------------------------------------------------------------------------------------

    private byte* RowPointer(int tier, long number) =>
        _base + _layout.TierOffset[tier] + (number % _layout.TierCapacity[tier] * _layout.RowBytes);

    private static DateTimeOffset ToTime(long ticks) => HistorySegments.ToTime(ticks);

    private static long FloorDiv(long value, long divisor) => HistorySegments.FloorDiv(value, divisor);

    /// <summary>
    /// Counts an operation that touches the memory, so <see cref="Dispose"/> can wait for it before unmapping.
    /// Dekker-style with full fences on both sides: either Dispose sees the count, or this sees the flag.
    /// </summary>
    private bool Enter()
    {
        Interlocked.Increment(ref _users);
        if (Volatile.Read(ref _disposed) == 0)
        {
            return true;
        }

        Interlocked.Decrement(ref _users);
        return false;
    }

    private void Exit() => Interlocked.Decrement(ref _users);
}
