using Helm.Core.Sensors;
using Helm.Runtime.Settings;

namespace Helm.Runtime;

/// <summary>
/// Evaluates the alert rules (spec section 11) on every tick: "sensor above/below threshold, held continuously for
/// at least the rule's duration". When a condition has held long enough an <see cref="AlertEvent"/> starts; it ends
/// at the first tick the condition no longer holds. An unavailable value (NaN) never satisfies a condition: HELM does
/// not alert on data it does not have.
/// </summary>
/// <remarks>
/// <see cref="OnSample"/> runs on the sampling thread and allocates nothing unless an alert starts or ends.
/// <see cref="Configure"/> and <see cref="Events"/> are thread-safe; a new configuration takes effect at the next
/// tick. <see cref="AlertChanged"/> is raised on the sampling thread.
/// </remarks>
public sealed class AlertEvaluator : ISampleSink
{
    /// <summary>How many events (firing and ended) are kept, newest first.</summary>
    public const int MaxEvents = 100;

    private readonly TimeProvider _time;
    private readonly Lock _eventsLock = new();
    private readonly List<AlertEvent> _events = [];
    private readonly List<AlertEvent> _changed = [];
    private AlertEvent[] _eventsSnapshot = [];
    private RuleState[]? _pending;
    private RuleState[] _rules = [];
    private SensorCatalog? _catalog;

    /// <param name="timeProvider">Must be the sampler's, so frame timestamps can be compared.</param>
    public AlertEvaluator(TimeProvider? timeProvider = null) => _time = timeProvider ?? TimeProvider.System;

    /// <summary>Firing alerts and those that ended recently, newest first.</summary>
    public IReadOnlyList<AlertEvent> Events => Volatile.Read(ref _eventsSnapshot);

    /// <summary>Raised on the sampling thread when an alert starts or ends.</summary>
    public event Action<AlertEvent>? AlertChanged;

    /// <summary>
    /// Replaces the rules (copied, so later changes to <paramref name="settings"/> have no effect). A rule that keeps
    /// its id and definition keeps its state; firing alerts of removed or changed rules end at the next tick.
    /// </summary>
    public void Configure(AlertSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var rules = new List<RuleState>();
        if (settings.Enabled)
        {
            foreach (var rule in settings.Rules)
            {
                if (rule is { Enabled: true })
                {
                    rules.Add(new RuleState(new RuleDefinition(rule.Id, rule.Name, rule.Sensor, rule.Condition,
                        rule.Threshold, rule.DurationSeconds, rule.Severity)));
                }
            }
        }

        Volatile.Write(ref _pending, [.. rules]);
    }

    public void OnSample(in SampleFrame frame)
    {
        if (Volatile.Read(ref _pending) is not null)
        {
            ApplyPending(frame.Time);
        }

        if (!ReferenceEquals(frame.Catalog, _catalog))
        {
            _catalog = frame.Catalog;
            foreach (var rule in _rules)
            {
                rule.Resolve(frame.Catalog);
            }
        }

        var values = frame.Values;
        foreach (var rule in _rules)
        {
            var value = rule.Index >= 0 && rule.Index < values.Length ? values[rule.Index] : double.NaN;
            rule.LastValue = value;
            if (rule.Holds(value))
            {
                if (!rule.Holding)
                {
                    rule.Holding = true;
                    rule.HoldingSince = frame.Timestamp;
                }

                if (rule.Active is null && _time.GetElapsedTime(rule.HoldingSince, frame.Timestamp) >= rule.Duration)
                {
                    Start(rule, value, frame.Time);
                }
            }
            else
            {
                rule.Holding = false;
                if (rule.Active is not null)
                {
                    End(rule, value, frame.Time);
                }
            }
        }

        if (_changed.Count > 0)
        {
            Publish();
        }
    }

    private void ApplyPending(DateTimeOffset now)
    {
        var next = Interlocked.Exchange(ref _pending, null);
        if (next is null)
        {
            return;
        }

        foreach (var old in _rules)
        {
            var kept = Array.Find(next, n => n.Definition == old.Definition && n.Active is null && !n.Holding);
            if (kept is not null)
            {
                kept.Holding = old.Holding;
                kept.HoldingSince = old.HoldingSince;
                kept.Active = old.Active;
            }
            else if (old.Active is not null)
            {
                End(old, old.LastValue, now);
            }
        }

        _rules = next;
        // Resolve the new rules against the current catalog in the same tick.
        _catalog = null;
    }

    private void Start(RuleState rule, double value, DateTimeOffset now)
    {
        var alert = new AlertEvent(rule.Definition.Id, rule.Definition.Name, rule.ResolvedSensor, value, now, null,
            rule.Definition.Severity);
        rule.Active = alert;
        lock (_eventsLock)
        {
            _events.Insert(0, alert);
            if (_events.Count > MaxEvents)
            {
                // Drop the oldest ended event; only when all are firing, the oldest firing one.
                var index = _events.FindLastIndex(static e => !e.IsActive);
                _events.RemoveAt(index >= 0 ? index : _events.Count - 1);
            }
        }

        _changed.Add(alert);
    }

    private void End(RuleState rule, double value, DateTimeOffset now)
    {
        var active = rule.Active!;
        var ended = active with { Value = value, Ended = now };
        rule.Active = null;
        lock (_eventsLock)
        {
            var index = _events.IndexOf(active);
            if (index >= 0)
            {
                _events[index] = ended;
            }
        }

        _changed.Add(ended);
    }

    private void Publish()
    {
        lock (_eventsLock)
        {
            Volatile.Write(ref _eventsSnapshot, [.. _events]);
        }

        var handler = AlertChanged;
        foreach (var alert in _changed)
        {
            try
            {
                handler?.Invoke(alert);
            }
#pragma warning disable CA1031 // A failing listener must not hide the other changes or stop the evaluation.
            catch (Exception)
#pragma warning restore CA1031
            {
            }
        }

        _changed.Clear();
    }

    private sealed record RuleDefinition(string Id, string Name, string Sensor, AlertCondition Condition,
        double Threshold, int DurationSeconds, AlertSeverity Severity);

    private sealed class RuleState
    {
        private readonly bool _valid;
        private readonly SensorId _sensor;
        private readonly SensorRole _role;

        public RuleState(RuleDefinition definition)
        {
            Definition = definition;
            Duration = TimeSpan.FromSeconds(Math.Max(0, definition.DurationSeconds));
            _valid = SettingsValidator.TryParseSensorReference(definition.Sensor, out _sensor, out _role) &&
                double.IsFinite(definition.Threshold);
            ResolvedSensor = _role == SensorRole.None && _valid ? _sensor : default;
        }

        public RuleDefinition Definition { get; }
        public TimeSpan Duration { get; }

        /// <summary>Slot of the sensor in the current catalog, or -1 when it does not exist (now).</summary>
        public int Index { get; private set; } = -1;

        public SensorId ResolvedSensor { get; private set; }
        public bool Holding { get; set; }
        public long HoldingSince { get; set; }
        public double LastValue { get; set; } = double.NaN;
        public AlertEvent? Active { get; set; }

        public void Resolve(SensorCatalog catalog)
        {
            SensorDescriptor? sensor = null;
            if (_valid)
            {
                if (_role != SensorRole.None)
                {
                    sensor = catalog.FindFirst(_role);
                }
                else if (catalog.TryGetSensor(_sensor, out var found))
                {
                    sensor = found;
                }
            }

            Index = sensor?.Index ?? -1;
            if (sensor is not null)
            {
                ResolvedSensor = sensor.Id;
            }
        }

        public bool Holds(double value) => double.IsFinite(value) &&
            (Definition.Condition == AlertCondition.Above ? value > Definition.Threshold : value < Definition.Threshold);
    }
}
