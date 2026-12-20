namespace Helm.Core.Sensors;

/// <summary>Immutable description of one sensor in a <see cref="SensorCatalog"/>.</summary>
public sealed class SensorDescriptor
{
    internal SensorDescriptor(SensorId id, int index, in SensorInfo info, string provider)
    {
        Id = id;
        Index = index;
        Name = info.Name;
        Kind = info.Kind;
        Role = info.Role;
        Cost = info.Cost;
        Component = info.Component;
        Provider = provider;
    }

    public SensorId Id { get; }

    /// <summary>Slot of this sensor's value in every <see cref="SampleFrame"/> of the same catalog version.</summary>
    public int Index { get; }

    /// <summary>Human-readable name, unique within its component ("Core 3", "Tctl", "Read").</summary>
    public string Name { get; }

    public SensorKind Kind { get; }
    public SensorUnit Unit => Kind.GetUnit();
    public SensorRole Role { get; }
    public SensorCost Cost { get; }
    public ComponentId Component { get; }

    /// <summary>Name of the provider that produces this sensor, for diagnostics.</summary>
    public string Provider { get; }

    public override string ToString() => $"{Id} [{Kind}]";
}

/// <summary>What a provider declares about a sensor during discovery.</summary>
/// <param name="Component">Component the sensor belongs to; must be declared by some provider.</param>
/// <param name="Key">Id segment(s) below the component, for example <c>utilization</c> or <c>temp/tctl</c>.</param>
/// <param name="Name">Display name, unique within the component.</param>
/// <param name="Kind">What is measured; fixes the unit.</param>
/// <param name="Role">Well-known meaning, or <see cref="SensorRole.None"/> for platform-specific sensors.</param>
/// <param name="Cost">Sampling cost; <see cref="SensorCost.High"/> sensors are on demand only.</param>
public readonly record struct SensorInfo(
    ComponentId Component,
    string Key,
    string Name,
    SensorKind Kind,
    SensorRole Role = SensorRole.None,
    SensorCost Cost = SensorCost.Low);
