using Helm.Core.Sensors;

namespace Helm.App.ViewModels;

/// <summary>
/// Finds the per-logical-processor utilization sensors for the heat strip.
/// </summary>
/// <remarks>
/// <see cref="SensorCatalog.FindAll(SensorRole)"/> cannot be used for this: the sampler keeps every role once per
/// component, and all cores of a package share the package component, so only core 0 keeps
/// <see cref="SensorRole.CpuCoreUtilization"/>. The cores are therefore matched by the shared id convention
/// <c>{package}/core/{n}/utilization</c> (see <see cref="ComponentIds.CpuPackage"/>). Results are cached per catalog.
/// </remarks>
public sealed class CpuCoreSensors
{
    private SensorCatalog? _catalog;
    private IReadOnlyList<SensorDescriptor> _sensors = [];

    public IReadOnlyList<SensorDescriptor> Find(SensorCatalog catalog)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        if (ReferenceEquals(catalog, _catalog))
        {
            return _sensors;
        }

        var sensors = new List<SensorDescriptor>();
        foreach (var component in catalog.Components)
        {
            if (component.Kind != ComponentKind.CpuPackage)
            {
                continue;
            }

            var prefix = component.Id.Value + "/core/";
            foreach (var sensor in catalog.GetSensors(component.Id))
            {
                var id = sensor.Id.Value;
                if (sensor.Kind == SensorKind.Utilization &&
                    id.StartsWith(prefix, StringComparison.Ordinal) &&
                    id.EndsWith("/utilization", StringComparison.Ordinal))
                {
                    sensors.Add(sensor);
                }
            }
        }

        _catalog = catalog;
        _sensors = sensors;
        return sensors;
    }
}
