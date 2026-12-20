namespace Helm.Core.Sensors;

/// <summary>Collects one provider's declarations during one discovery.</summary>
internal sealed class ProviderRegistration : ISensorRegistrar
{
    private readonly HashSet<SensorId> _ids = [];
    private readonly List<ComponentInfo> _components = [];
    private readonly List<RegisteredSensor> _sensors = [];
    private readonly List<string> _diagnostics = [];
    private bool _sealed;

    public static ProviderRegistration Empty { get; } = CreateSealed();

    public IReadOnlyList<ComponentInfo> Components => _components;
    public IReadOnlyList<RegisteredSensor> Sensors => _sensors;
    public IReadOnlyList<string> Diagnostics => _diagnostics;

    public void AddComponent(in ComponentInfo component)
    {
        ThrowIfSealed();
        ArgumentException.ThrowIfNullOrWhiteSpace(component.Name, nameof(component));
        _ = component.Id.Value ?? throw new ArgumentException("Component id is missing.", nameof(component));
        _components.Add(component);
    }

    public SensorHandle AddSensor(in SensorInfo sensor)
    {
        ThrowIfSealed();
        ArgumentException.ThrowIfNullOrWhiteSpace(sensor.Name, nameof(sensor));
        _ = sensor.Component.Value ?? throw new ArgumentException("Sensor component id is missing.", nameof(sensor));
        _ = sensor.Kind.GetUnit(); // rejects undefined kinds

        var id = SensorId.Create(sensor.Component, sensor.Key);
        if (!_ids.Add(id))
        {
            throw new ArgumentException($"Sensor id '{id}' was declared twice.", nameof(sensor));
        }

        _sensors.Add(new RegisteredSensor(id, sensor));
        return new SensorHandle(_sensors.Count - 1);
    }

    public void AddDiagnostic(string message)
    {
        ThrowIfSealed();
        ArgumentException.ThrowIfNullOrWhiteSpace(message);
        _diagnostics.Add(message);
    }

    /// <summary>
    /// True when <paramref name="other"/> declares the same components and sensors in the same order, so the value
    /// layout and every handle stay valid and no new catalog is needed. Diagnostics do not count.
    /// </summary>
    public bool HasSameLayout(ProviderRegistration other)
    {
        ArgumentNullException.ThrowIfNull(other);
        if (ReferenceEquals(this, other))
        {
            return true;
        }

        if (_sensors.Count != other._sensors.Count || _components.Count != other._components.Count)
        {
            return false;
        }

        for (var i = 0; i < _sensors.Count; i++)
        {
            if (_sensors[i] != other._sensors[i])
            {
                return false;
            }
        }

        for (var i = 0; i < _components.Count; i++)
        {
            if (!SameComponent(_components[i], other._components[i]))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Called when discovery ends; a provider that kept the registrar cannot add sensors later.</summary>
    public void Seal() => _sealed = true;

    private void ThrowIfSealed()
    {
        if (_sealed)
        {
            throw new InvalidOperationException("Sensors can only be declared during ISensorProvider.Discover.");
        }
    }

    private static bool SameComponent(in ComponentInfo a, in ComponentInfo b)
    {
        if (a.Id != b.Id || a.Kind != b.Kind || a.Name != b.Name || a.Parent != b.Parent ||
            a.IsReference != b.IsReference)
        {
            return false;
        }

        var left = a.Properties;
        var right = b.Properties;
        if (left is null || right is null)
        {
            return (left?.Count ?? 0) == (right?.Count ?? 0);
        }

        if (left.Count != right.Count)
        {
            return false;
        }

        foreach (var (key, value) in left)
        {
            if (!right.TryGetValue(key, out var otherValue) || otherValue != value)
            {
                return false;
            }
        }

        return true;
    }

    private static ProviderRegistration CreateSealed()
    {
        var registration = new ProviderRegistration();
        registration.Seal();
        return registration;
    }
}

internal readonly record struct RegisteredSensor(SensorId Id, SensorInfo Info);
