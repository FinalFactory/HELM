using System.Diagnostics.CodeAnalysis;

namespace Helm.Core.Sensors;

/// <summary>
/// Immutable list of all components and sensors for one topology. A new catalog with a higher
/// <see cref="Version"/> replaces it when devices appear or disappear. Safe to share across threads.
/// </summary>
public sealed class SensorCatalog
{
    private static readonly IReadOnlyList<SensorDescriptor> NoSensors = [];
    private static readonly IReadOnlyList<HardwareComponent> NoComponents = [];

    private readonly Dictionary<SensorId, SensorDescriptor> _sensorsById;
    private readonly Dictionary<ComponentId, HardwareComponent> _componentsById;
    private readonly Dictionary<SensorRole, SensorDescriptor[]> _sensorsByRole;
    private readonly Dictionary<ComponentId, SensorDescriptor[]> _sensorsByComponent;
    private readonly Dictionary<ComponentId, HardwareComponent[]> _childrenByComponent;

    public static SensorCatalog Empty { get; } = new(0, [], []);

    internal SensorCatalog(int version, SensorDescriptor[] sensors, HardwareComponent[] components)
    {
        Version = version;
        Sensors = sensors;
        Components = components;

        _sensorsById = sensors.ToDictionary(static s => s.Id);
        _componentsById = components.ToDictionary(static c => c.Id);
        _sensorsByRole = sensors.Where(static s => s.Role != SensorRole.None)
            .GroupBy(static s => s.Role)
            .ToDictionary(static g => g.Key, static g => g.ToArray());
        _sensorsByComponent = sensors.GroupBy(static s => s.Component)
            .ToDictionary(static g => g.Key, static g => g.ToArray());
        _childrenByComponent = components.Where(static c => c.Parent is not null)
            .GroupBy(static c => c.Parent!.Value)
            .ToDictionary(static g => g.Key, static g => g.ToArray());
    }

    /// <summary>Increases with every topology change.</summary>
    public int Version { get; }

    /// <summary>All sensors; <c>Sensors[i].Index == i</c>.</summary>
    public IReadOnlyList<SensorDescriptor> Sensors { get; }

    public IReadOnlyList<HardwareComponent> Components { get; }

    public bool TryGetSensor(SensorId id, [NotNullWhen(true)] out SensorDescriptor? sensor) =>
        _sensorsById.TryGetValue(id, out sensor);

    public bool TryGetComponent(ComponentId id, [NotNullWhen(true)] out HardwareComponent? component) =>
        _componentsById.TryGetValue(id, out component);

    /// <summary>First sensor with the role, in provider order (vendor providers before generic ones).</summary>
    public SensorDescriptor? FindFirst(SensorRole role) =>
        _sensorsByRole.TryGetValue(role, out var sensors) ? sensors[0] : null;

    /// <summary>All sensors with the role, in provider order.</summary>
    public IReadOnlyList<SensorDescriptor> FindAll(SensorRole role) =>
        _sensorsByRole.TryGetValue(role, out var sensors) ? sensors : NoSensors;

    /// <summary>First sensor with the role on one component (for example the temperature of one GPU).</summary>
    public SensorDescriptor? FindFirst(ComponentId component, SensorRole role)
    {
        foreach (var sensor in GetSensors(component))
        {
            if (sensor.Role == role)
            {
                return sensor;
            }
        }

        return null;
    }

    public IReadOnlyList<SensorDescriptor> GetSensors(ComponentId component) =>
        _sensorsByComponent.TryGetValue(component, out var sensors) ? sensors : NoSensors;

    public IReadOnlyList<HardwareComponent> GetChildren(ComponentId component) =>
        _childrenByComponent.TryGetValue(component, out var children) ? children : NoComponents;
}
