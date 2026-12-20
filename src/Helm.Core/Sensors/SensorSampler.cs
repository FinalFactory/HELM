using System.Diagnostics;

namespace Helm.Core.Sensors;

/// <summary>
/// Drives all providers, owns the value buffer and publishes one <see cref="SampleFrame"/> per tick to the
/// sinks. Single-threaded and deterministic: <see cref="SensorEngine"/> calls <see cref="SampleOnce"/> from its
/// sampling thread; tests call it directly.
/// </summary>
/// <remarks>
/// Values of all providers live in one contiguous buffer; each provider owns a fixed range of it.
/// A tick allocates nothing. Allocation happens only when the topology changes.
/// </remarks>
public sealed class SensorSampler : IDisposable
{
    private ProviderSlot[] _slots;

    // Provider list handed in by SetProviders, applied by the sampling thread at the start of the next tick.
    private readonly Lock _providerLock = new();
    private ISensorProvider[]? _pendingProviders;
    private readonly SensorSamplerOptions _options;
    private readonly TimeProvider _time;

    private readonly Lock _requestLock = new();
    private readonly Dictionary<SensorId, int> _requests = [];
    private volatile bool _activationDirty;

    private readonly Lock _sinkLock = new();
    private ISampleSink[] _sinks = [];

    // Guards provider bookkeeping and statistics read by other threads.
    private readonly Lock _statusLock = new();

    private SensorCatalog _catalog = SensorCatalog.Empty;
    private double[] _values = [];
    private bool[] _active = [];
    private bool _initialized;
    private bool _disposed;
    private int _busy;
    private long _sequence;

    private long _tickCount;
    private long _totalTickTicks;
    private long _lastTickTicks;
    private string? _lastSinkError;

    public SensorSampler(IEnumerable<ISensorProvider> providers, SensorSamplerOptions? options = null,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(providers);
        _slots = providers.Select(static p => new ProviderSlot(p ?? throw new ArgumentException(
            "Provider list contains null.", nameof(providers)))).ToArray();
        _options = options ?? new SensorSamplerOptions();
        _time = timeProvider ?? TimeProvider.System;
        ArgumentOutOfRangeException.ThrowIfLessThan(_options.MaxConsecutiveFailures, 1, nameof(options));
    }

    /// <summary>The current catalog. Replaced (never mutated) when the topology changes.</summary>
    public SensorCatalog Catalog => Volatile.Read(ref _catalog);

    /// <summary>Raised on the sampling thread after the catalog was replaced.</summary>
    public event Action<SensorCatalog>? CatalogChanged;

    /// <summary>Adds a sink. Thread-safe; takes effect on the next tick.</summary>
    public void AddSink(ISampleSink sink)
    {
        ArgumentNullException.ThrowIfNull(sink);
        lock (_sinkLock)
        {
            _sinks = [.. _sinks, sink];
        }
    }

    public void RemoveSink(ISampleSink sink)
    {
        lock (_sinkLock)
        {
            _sinks = Array.FindAll(_sinks, s => !ReferenceEquals(s, sink));
        }
    }

    /// <summary>
    /// Keeps a sensor sampled even if it is on-demand (<see cref="SensorCost.High"/>) until the returned token is
    /// disposed. Requests are counted, keyed by id, and survive topology changes. Thread-safe.
    /// </summary>
    public IDisposable Request(SensorId id)
    {
        lock (_requestLock)
        {
            _requests[id] = _requests.GetValueOrDefault(id) + 1;
        }

        _activationDirty = true;
        return new RequestToken(this, id);
    }

    /// <summary>
    /// Replaces the provider list (a module was switched on or off). Thread-safe; applied by the sampling thread at
    /// the start of the next tick. Providers that stay (same instance) keep their state; removed ones are disposed on
    /// the sampling thread; new ones are discovered. The order of <paramref name="providers"/> is the new provider
    /// order. The sampler owns every provider passed here.
    /// </summary>
    public void SetProviders(IEnumerable<ISensorProvider> providers)
    {
        ArgumentNullException.ThrowIfNull(providers);
        var list = providers.ToArray();
        if (Array.Exists(list, static p => p is null))
        {
            throw new ArgumentException("Provider list contains null.", nameof(providers));
        }

        if (list.Distinct(ReferenceEqualityComparer.Instance).Count() != list.Length)
        {
            throw new ArgumentException("Provider list contains the same provider twice.", nameof(providers));
        }

        ObjectDisposedException.ThrowIf(_disposed, this);
        ISensorProvider[]? replaced;
        lock (_providerLock)
        {
            replaced = _pendingProviders;
            _pendingProviders = list;
        }

        // A pending list that never got applied is superseded: dispose the providers it alone introduced.
        if (replaced is not null)
        {
            DisposeUnused(replaced, list);
        }
    }

    /// <summary>Discovers all providers. Called by the first <see cref="SampleOnce"/> if not called before.</summary>
    public void Initialize()
    {
        EnterTick();
        try
        {
            InitializeCore();
        }
        finally
        {
            ExitTick();
        }
    }

    /// <summary>Samples every due provider and publishes one frame to the sinks. Not reentrant.</summary>
    public void SampleOnce()
    {
        EnterTick();
        try
        {
            var tickStart = Stopwatch.GetTimestamp();
            InitializeCore();

            if (_activationDirty)
            {
                ApplyActivation();
            }

            var now = _time.GetTimestamp();

            // A provider whose topology changed is rediscovered and sampled again within the same tick, keeping
            // its timing, so device hotplug never blanks a tick or resets the rates of devices that stayed.
            var layoutChanged = false;
            foreach (var slot in _slots)
            {
                if (slot.PendingTopology)
                {
                    layoutChanged |= DiscoverSlot(slot, now, preserveTiming: true);
                }
            }

            if (layoutChanged)
            {
                RebuildLayout(now);
            }

            var anyOutcome = false;
            foreach (var slot in _slots)
            {
                anyOutcome |= SampleSlot(slot, now, allowTopologyResample: true) != SlotOutcome.None;
            }

            if (anyOutcome)
            {
                layoutChanged = false;
                foreach (var slot in _slots)
                {
                    if (slot.Outcome == SlotOutcome.TopologyChanged)
                    {
                        layoutChanged |= DiscoverSlot(slot, now, preserveTiming: true);
                    }
                }

                if (layoutChanged)
                {
                    RebuildLayout(now);
                }

                foreach (var slot in _slots)
                {
                    if (slot.Outcome == SlotOutcome.TopologyChanged)
                    {
                        // A second change in the same tick waits for the next tick (PendingTopology).
                        SampleSlot(slot, now, allowTopologyResample: false);
                    }
                }
            }

            Publish(now);

            // Faulted providers are retried after the frame is out; a retry that changes nothing rebuilds nothing.
            layoutChanged = false;
            foreach (var slot in _slots)
            {
                if (slot.Outcome == SlotOutcome.RetryDue)
                {
                    layoutChanged |= DiscoverSlot(slot, now, preserveTiming: false);
                }
            }

            if (layoutChanged)
            {
                RebuildLayout(now);
            }

            var tickTicks = Stopwatch.GetTimestamp() - tickStart;
            lock (_statusLock)
            {
                _tickCount++;
                _totalTickTicks += tickTicks;
                _lastTickTicks = tickTicks;
            }
        }
        finally
        {
            ExitTick();
        }
    }

    public IReadOnlyList<ProviderStatus> GetProviderStatuses()
    {
        lock (_statusLock)
        {
            return _slots.Select(static s => s.ToStatus()).ToArray();
        }
    }

    public SamplerStatistics GetStatistics()
    {
        var catalog = Catalog;
        lock (_statusLock)
        {
            var average = _tickCount == 0 ? TimeSpan.Zero : Stopwatch.GetElapsedTime(0, _totalTickTicks / _tickCount);
            return new SamplerStatistics(_tickCount, Stopwatch.GetElapsedTime(0, _lastTickTicks), average,
                catalog.Version, catalog.Sensors.Count, _lastSinkError);
        }
    }

    /// <summary>Disposes all providers. Call after sampling has stopped.</summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        ISensorProvider[]? pending;
        lock (_providerLock)
        {
            pending = _pendingProviders;
            _pendingProviders = null;
        }

        var active = _slots.Select(static s => s.Provider).ToArray();
        if (pending is not null)
        {
            DisposeUnused(pending, active);
        }

        foreach (var provider in active)
        {
            DisposeQuietly(provider);
        }
    }

    private void InitializeCore()
    {
        ApplyPendingProviders();
        if (_initialized)
        {
            return;
        }

        var now = _time.GetTimestamp();
        foreach (var slot in _slots)
        {
            DiscoverSlot(slot, now, preserveTiming: false);
        }

        RebuildLayout(now);
        _initialized = true;
    }

    /// <summary>Samples one provider if it is due and records what the tick must do next in its Outcome.</summary>
    private SlotOutcome SampleSlot(ProviderSlot slot, long now, bool allowTopologyResample)
    {
        slot.Outcome = SlotOutcome.None;
        if (slot.State == ProviderState.Faulted)
        {
            if (allowTopologyResample && now >= slot.RetryAt)
            {
                slot.Outcome = SlotOutcome.RetryDue;
            }

            return slot.Outcome;
        }

        if (slot.Count > 0 && !_active.AsSpan(slot.Offset, slot.Count).Contains(true))
        {
            if (slot.State != ProviderState.Idle)
            {
                _values.AsSpan(slot.Offset, slot.Count).Fill(double.NaN);
                lock (_statusLock)
                {
                    slot.State = ProviderState.Idle;
                    slot.HasSampled = false;
                    slot.ConsecutiveFailures = 0;
                }
            }

            return SlotOutcome.None;
        }

        var elapsed = slot.HasSampled ? _time.GetElapsedTime(slot.LastSampleTimestamp, now) : TimeSpan.Zero;
        if (allowTopologyResample && slot.HasSampled && !IsDue(slot.MinimumInterval, elapsed))
        {
            return SlotOutcome.None;
        }

        var values = _values.AsSpan(slot.Offset, slot.Count);
        values.Fill(double.NaN);
        var context = new SampleContext(now, elapsed, !slot.HasSampled);

        SampleStatus status;
        string? error = null;
        var start = Stopwatch.GetTimestamp();
        try
        {
            status = slot.Provider.Sample(new SensorWriter(values, _active.AsSpan(slot.Offset, slot.Count)), in context);
        }
#pragma warning disable CA1031 // A provider bug must degrade to "not available", never stop sampling.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            status = SampleStatus.Failed;
            error = Describe(ex);
        }

        var duration = Stopwatch.GetTimestamp() - start;

        lock (_statusLock)
        {
            slot.RecordDuration(duration);
            switch (status)
            {
                case SampleStatus.Failed:
                    values.Fill(double.NaN);
                    slot.ConsecutiveFailures++;
                    slot.LastError = error ?? "The provider reported that nothing could be read.";
                    slot.HasSampled = false;
                    if (slot.ConsecutiveFailures >= _options.MaxConsecutiveFailures)
                    {
                        Fault(slot, now, slot.LastError);
                    }
                    else
                    {
                        slot.State = ProviderState.Failing;
                    }

                    return SlotOutcome.None;

                case SampleStatus.TopologyChanged:
                    // Contract: nothing from this call counts and the provider's delta state did not advance, so the
                    // timing stays untouched and the provider is sampled again after rediscovery.
                    values.Fill(double.NaN);
                    slot.ConsecutiveFailures = 0;
                    slot.LastError = null;
                    slot.PendingTopology = !allowTopologyResample;
                    slot.Outcome = allowTopologyResample ? SlotOutcome.TopologyChanged : SlotOutcome.None;
                    return slot.Outcome;

                default:
                    slot.ConsecutiveFailures = 0;
                    slot.FaultCount = 0;
                    slot.LastError = null;
                    slot.State = ProviderState.Active;
                    slot.LastSampleTimestamp = now;
                    slot.HasSampled = true;
                    return SlotOutcome.None;
            }
        }
    }

    private bool IsDue(TimeSpan minimumInterval, TimeSpan elapsed) =>
        minimumInterval <= TimeSpan.Zero || elapsed >= minimumInterval * _options.DueTolerance;

    private void Publish(long now)
    {
        var sequence = ++_sequence;
        var sinks = Volatile.Read(ref _sinks);
        if (sinks.Length == 0)
        {
            return;
        }

        var frame = new SampleFrame(_catalog, _values, now, _time.GetUtcNow(), sequence);
        foreach (var sink in sinks)
        {
            try
            {
                sink.OnSample(in frame);
            }
#pragma warning disable CA1031 // A failing consumer must not stop sampling for the others.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                lock (_statusLock)
                {
                    _lastSinkError = $"{sink.GetType().Name}: {Describe(ex)}";
                }
            }
        }
    }

    /// <summary>Runs discovery for one provider.</summary>
    /// <param name="slot">The provider's slot.</param>
    /// <param name="now">Current timestamp, for fault retry scheduling.</param>
    /// <param name="preserveTiming">
    /// True after a topology change: the provider keeps its sample timing so devices that stayed keep their rates.
    /// False for the first discovery and fault retries, which start over.
    /// </param>
    /// <returns>True when the provider's declarations differ from before, so the layout must be rebuilt.</returns>
    private bool DiscoverSlot(ProviderSlot slot, long now, bool preserveTiming)
    {
        var registration = new ProviderRegistration();
        string? error = null;
        try
        {
            slot.Provider.Discover(registration);
        }
#pragma warning disable CA1031 // A provider that cannot discover is faulted and retried later.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            error = Describe(ex);
        }

        registration.Seal();
        TimeSpan minimumInterval;
        try
        {
            minimumInterval = slot.Provider.MinimumInterval;
        }
#pragma warning disable CA1031
        catch (Exception ex)
#pragma warning restore CA1031
        {
            minimumInterval = TimeSpan.Zero;
            error ??= Describe(ex);
        }

        lock (_statusLock)
        {
            var previous = slot.Registration;
            var rejected = slot.RejectedRegistration;
            slot.RejectedRegistration = null;
            if (error is null && rejected is not null && registration.HasSameLayout(rejected) &&
                FindConflict(registration, CollectOwners(except: slot)) is { } conflict)
            {
                // Still the same id conflict: stay faulted with the same (empty) layout, no new catalog.
                slot.RejectedRegistration = registration;
                Fault(slot, now, conflict);
                return false;
            }

            slot.PendingTopology = false;
            slot.MinimumInterval = minimumInterval;
            if (!preserveTiming || error is not null)
            {
                slot.HasSampled = false;
                slot.ConsecutiveFailures = 0;
            }

            if (error is null)
            {
                slot.Registration = registration;
                slot.State = slot.HasSampled ? ProviderState.Active : ProviderState.Pending;
                slot.LastError = null;
            }
            else
            {
                slot.Registration = ProviderRegistration.Empty;
                Fault(slot, now, error);
            }

            return !slot.Registration.HasSameLayout(previous);
        }
    }

    private void RebuildLayout(long now)
    {
        var oldCatalog = _catalog;
        var oldValues = _values;

        var components = new Dictionary<ComponentId, ComponentBuilder>();
        var componentOrder = new List<ComponentId>();
        var sensors = new List<SensorDescriptor>();
        var owners = new Dictionary<SensorId, string>();
        var roles = new HashSet<(ComponentId, SensorRole)>();

        lock (_statusLock)
        {
            foreach (var slot in _slots)
            {
                var conflict = FindConflict(slot.Registration, owners);
                if (conflict is not null)
                {
                    // Remember what was rejected, so a retry that declares the same ids again changes nothing.
                    slot.RejectedRegistration = slot.Registration;
                    slot.Registration = ProviderRegistration.Empty;
                    Fault(slot, now, conflict);
                }

                foreach (var component in slot.Registration.Components)
                {
                    if (components.TryGetValue(component.Id, out var existing))
                    {
                        existing.Merge(component);
                    }
                    else
                    {
                        components.Add(component.Id, new ComponentBuilder(component));
                        componentOrder.Add(component.Id);
                    }
                }

                slot.Offset = sensors.Count;
                slot.Count = slot.Registration.Sensors.Count;
                foreach (var sensor in slot.Registration.Sensors)
                {
                    // A role exists once per component: the first provider in order keeps it (vendor before
                    // generic), later ones become plain sensors, so FindAll never counts one device twice.
                    var info = sensor.Info;
                    if (info.Role != SensorRole.None && !info.Role.IsPerInstance() &&
                        !roles.Add((info.Component, info.Role)))
                    {
                        info = info with { Role = SensorRole.None };
                    }

                    sensors.Add(new SensorDescriptor(sensor.Id, sensors.Count, info, slot.Provider.Name));
                    owners[sensor.Id] = slot.Provider.Name;
                }
            }
        }

        // A sensor on an undeclared component, or a component whose parent nobody declared, still gets a
        // component, so the tree has no dangling references.
        foreach (var sensor in sensors)
        {
            AddPlaceholder(components, componentOrder, sensor.Component);
        }

        for (var i = 0; i < componentOrder.Count; i++)
        {
            if (components[componentOrder[i]].Parent is { } parent)
            {
                AddPlaceholder(components, componentOrder, parent);
            }
        }

        var values = new double[sensors.Count];
        values.AsSpan().Fill(double.NaN);
        foreach (var sensor in sensors)
        {
            if (oldCatalog.TryGetSensor(sensor.Id, out var old))
            {
                values[sensor.Index] = oldValues[old.Index];
            }
        }

        var catalog = new SensorCatalog(oldCatalog.Version + 1, [.. sensors],
            componentOrder.Select(id => components[id].Build()).ToArray());

        _values = values;
        _active = new bool[sensors.Count];
        Volatile.Write(ref _catalog, catalog);
        ApplyActivation();

        try
        {
            CatalogChanged?.Invoke(catalog);
        }
#pragma warning disable CA1031 // A failing listener must not stop sampling.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            lock (_statusLock)
            {
                _lastSinkError = $"CatalogChanged: {Describe(ex)}";
            }
        }
    }

    private static void AddPlaceholder(Dictionary<ComponentId, ComponentBuilder> components,
        List<ComponentId> componentOrder, ComponentId id)
    {
        if (components.ContainsKey(id))
        {
            return;
        }

        var info = id == ComponentIds.System
            ? new ComponentInfo(id, ComponentKind.System, Environment.MachineName)
            : new ComponentInfo(id, ComponentKind.Other, id.Value);
        components.Add(id, new ComponentBuilder(info));
        componentOrder.Add(id);
    }

    private Dictionary<SensorId, string> CollectOwners(ProviderSlot except)
    {
        var owners = new Dictionary<SensorId, string>();
        foreach (var slot in _slots)
        {
            if (!ReferenceEquals(slot, except))
            {
                foreach (var sensor in slot.Registration.Sensors)
                {
                    owners.TryAdd(sensor.Id, slot.Provider.Name);
                }
            }
        }

        return owners;
    }

    private static string? FindConflict(ProviderRegistration registration, Dictionary<SensorId, string> owners)
    {
        foreach (var sensor in registration.Sensors)
        {
            if (owners.TryGetValue(sensor.Id, out var owner))
            {
                return $"Sensor id '{sensor.Id}' is already declared by provider '{owner}'.";
            }
        }

        return null;
    }

    private void ApplyActivation()
    {
        // Cleared before reading so a request that arrives meanwhile marks it dirty again.
        _activationDirty = false;
        var sensors = _catalog.Sensors;
        lock (_requestLock)
        {
            for (var i = 0; i < sensors.Count; i++)
            {
                var sensor = sensors[i];
                _active[i] = sensor.Cost != SensorCost.High || _requests.ContainsKey(sensor.Id);
            }
        }
    }

    private void Fault(ProviderSlot slot, long now, string error)
    {
        slot.State = ProviderState.Faulted;
        slot.LastError = error;
        slot.HasSampled = false;
        slot.PendingTopology = false;

        // Exponential backoff, so a provider that can never work costs one attempt per MaxFaultRetryDelay.
        var delay = _options.FaultRetryDelay * Math.Pow(2, Math.Min(slot.FaultCount, 16));
        if (delay > _options.MaxFaultRetryDelay)
        {
            delay = _options.MaxFaultRetryDelay;
        }

        slot.FaultCount++;
        slot.RetryAt = now + (long)(delay.TotalSeconds * _time.TimestampFrequency);
    }

    /// <summary>Swaps in a pending provider list. Sampling thread only.</summary>
    private void ApplyPendingProviders()
    {
        ISensorProvider[]? pending;
        lock (_providerLock)
        {
            pending = _pendingProviders;
            _pendingProviders = null;
        }

        if (pending is null)
        {
            return;
        }

        var current = new Dictionary<ISensorProvider, ProviderSlot>(ReferenceEqualityComparer.Instance);
        foreach (var slot in _slots)
        {
            current[slot.Provider] = slot;
        }

        var added = new List<ProviderSlot>();
        var slots = new ProviderSlot[pending.Length];
        for (var i = 0; i < pending.Length; i++)
        {
            if (!current.Remove(pending[i], out var slot))
            {
                slot = new ProviderSlot(pending[i]);
                added.Add(slot);
            }

            slots[i] = slot;
        }

        lock (_statusLock)
        {
            _slots = slots;
        }

        foreach (var removed in current.Values)
        {
            DisposeQuietly(removed.Provider);
        }

        if (!_initialized)
        {
            return;
        }

        var now = _time.GetTimestamp();
        foreach (var slot in added)
        {
            DiscoverSlot(slot, now, preserveTiming: false);
        }

        RebuildLayout(now);
    }

    private static void DisposeUnused(ISensorProvider[] candidates, ISensorProvider[] keep)
    {
        var kept = new HashSet<ISensorProvider>(keep, ReferenceEqualityComparer.Instance);
        foreach (var provider in candidates)
        {
            if (!kept.Contains(provider))
            {
                DisposeQuietly(provider);
            }
        }
    }

    private static void DisposeQuietly(ISensorProvider provider)
    {
        try
        {
            provider.Dispose();
        }
#pragma warning disable CA1031 // One broken provider must not keep the others from releasing their handles.
        catch (Exception)
#pragma warning restore CA1031
        {
        }
    }

    private void Release(SensorId id)
    {
        lock (_requestLock)
        {
            if (_requests.TryGetValue(id, out var count))
            {
                if (count <= 1)
                {
                    _requests.Remove(id);
                }
                else
                {
                    _requests[id] = count - 1;
                }
            }
        }

        _activationDirty = true;
    }

    private void EnterTick()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (Interlocked.Exchange(ref _busy, 1) != 0)
        {
            throw new InvalidOperationException("The sampler is already sampling on another thread.");
        }
    }

    private void ExitTick() => Volatile.Write(ref _busy, 0);

    private static string Describe(Exception ex) => $"{ex.GetType().Name}: {ex.Message}";

    private sealed class RequestToken(SensorSampler owner, SensorId id) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                owner.Release(id);
            }
        }
    }

    private sealed class ComponentBuilder(ComponentInfo first)
    {
        private static readonly Dictionary<string, string> EmptyProperties = [];

        private ComponentInfo _info = first;
        private Dictionary<string, string>? _properties = first.Properties is null ? null : new(first.Properties);

        public ComponentId? Parent => _info.Parent;

        /// <summary>
        /// The first full declaration fixes kind, name and parent; a reference declaration only holds the place
        /// until one arrives. Properties are merged, the first value per key wins.
        /// </summary>
        public void Merge(in ComponentInfo other)
        {
            if (_info.IsReference && !other.IsReference)
            {
                _info = other;
            }

            if (other.Properties is null)
            {
                return;
            }

            _properties ??= [];
            foreach (var (key, value) in other.Properties)
            {
                _properties.TryAdd(key, value);
            }
        }

        public HardwareComponent Build() => new(_info.Id, _info.Kind, _info.Name, _info.Parent,
            _properties ?? (IReadOnlyDictionary<string, string>)EmptyProperties);
    }

    private enum SlotOutcome : byte
    {
        None,
        TopologyChanged,
        RetryDue,
    }

    private sealed class ProviderSlot(ISensorProvider provider)
    {
        public ISensorProvider Provider { get; } = provider;
        public ProviderRegistration Registration { get; set; } = ProviderRegistration.Empty;
        public ProviderState State { get; set; } = ProviderState.Pending;
        public TimeSpan MinimumInterval { get; set; }
        public int Offset { get; set; }
        public int Count { get; set; }
        public bool PendingTopology { get; set; }
        public ProviderRegistration? RejectedRegistration { get; set; }
        public SlotOutcome Outcome { get; set; }
        public int FaultCount { get; set; }
        public bool HasSampled { get; set; }
        public long LastSampleTimestamp { get; set; }
        public long RetryAt { get; set; }
        public int ConsecutiveFailures { get; set; }
        public string? LastError { get; set; }

        private long _sampleCount;
        private long _totalTicks;
        private long _lastTicks;

        public void RecordDuration(long stopwatchTicks)
        {
            _sampleCount++;
            _totalTicks += stopwatchTicks;
            _lastTicks = stopwatchTicks;
        }

        public ProviderStatus ToStatus() => new(
            Provider.Name,
            State,
            Count,
            ConsecutiveFailures,
            LastError,
            _sampleCount,
            Stopwatch.GetElapsedTime(0, _lastTicks),
            _sampleCount == 0 ? TimeSpan.Zero : Stopwatch.GetElapsedTime(0, _totalTicks / _sampleCount),
            Registration.Diagnostics);
    }
}
