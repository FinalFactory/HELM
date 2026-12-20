using Helm.Core.Sensors;

namespace Helm.App.ViewModels.Performance;

/// <summary>
/// The sensors of one device: its component and every component below it (the CPU's packages), in catalog order.
/// Several providers merge onto one component (NVML and D3D on a GPU, hwmon or EMI on a CPU package), so a device sees
/// all of them without knowing which provider declared what.
/// </summary>
public sealed class DeviceScope
{
    private readonly SensorCatalog _catalog;

    public DeviceScope(SensorCatalog catalog, ComponentId root)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        _catalog = catalog;
        Root = root;
        catalog.TryGetComponent(root, out var component);
        Component = component;

        var components = new List<ComponentId>();
        var sensors = new List<SensorDescriptor>();
        Collect(root, components, sensors, 0);
        Components = components;
        Sensors = sensors;
    }

    public ComponentId Root { get; }

    /// <summary>The root component, or null when the catalog does not describe it.</summary>
    public HardwareComponent? Component { get; }

    /// <summary>The root and its descendants.</summary>
    public IReadOnlyList<ComponentId> Components { get; }

    public IReadOnlyList<SensorDescriptor> Sensors { get; }

    /// <summary>First sensor with the role on the device (root first, then its descendants).</summary>
    public SensorDescriptor? Find(SensorRole role)
    {
        foreach (var sensor in Sensors)
        {
            if (sensor.Role == role)
            {
                return sensor;
            }
        }

        return null;
    }

    /// <summary>The root's sensor with the key (<c>link-speed</c>, <c>cached</c>); keys are a stable contract.</summary>
    public SensorDescriptor? FindKey(string key) =>
        _catalog.TryGetSensor(SensorId.Create(Root, key), out var sensor) ? sensor : null;

    private void Collect(ComponentId id, List<ComponentId> components, List<SensorDescriptor> sensors, int depth)
    {
        // Parents form a tree; the depth bound only guards against a malformed cycle.
        if (depth > 16 || components.Contains(id))
        {
            return;
        }

        components.Add(id);
        sensors.AddRange(_catalog.GetSensors(id));
        foreach (var child in _catalog.GetChildren(id))
        {
            Collect(child.Id, components, sensors, depth + 1);
        }
    }
}
