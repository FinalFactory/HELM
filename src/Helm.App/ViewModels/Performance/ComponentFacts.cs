using System.Globalization;
using Helm.App.Formatting;
using Helm.Core.Sensors;

namespace Helm.App.ViewModels.Performance;

/// <summary>
/// Static facts of a component (<see cref="HardwareComponent.Properties"/>) as labelled texts. Well-known keys from
/// <see cref="ComponentProperties"/> get readable labels and units; backend-specific keys are shown as they are, so a
/// platform-only property still appears.
/// </summary>
public static class ComponentFacts
{
    public static IReadOnlyList<FactViewModel> Describe(HardwareComponent component, ValueFormatter formatter)
    {
        ArgumentNullException.ThrowIfNull(component);
        ArgumentNullException.ThrowIfNull(formatter);
        var facts = new List<FactViewModel>();
        var pciId = PciId(component);
        foreach (var (key, value) in component.Properties.OrderBy(static p => Order(p.Key)).ThenBy(static p => p.Key,
                     StringComparer.Ordinal))
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                continue;
            }

            switch (key)
            {
                case ComponentProperties.PciDeviceId:
                    continue;
                case ComponentProperties.PciVendorId:
                    facts.Add(new FactViewModel("PCI id", pciId ?? value));
                    continue;
                case ComponentProperties.CapacityBytes or ComponentProperties.DedicatedMemoryBytes or
                    ComponentProperties.SharedMemoryBytes:
                    facts.Add(new FactViewModel(Label(key), Number(component, key, SensorUnit.Byte, formatter) ?? value));
                    continue;
                case ComponentProperties.PowerLimitWatts:
                    facts.Add(new FactViewModel(Label(key), Number(component, key, SensorUnit.Watt, formatter) ?? value));
                    continue;
                default:
                    facts.Add(new FactViewModel(Label(key), value));
                    continue;
            }
        }

        return facts;
    }

    /// <summary>A readable label for a property key.</summary>
    public static string Label(string key) => key switch
    {
        ComponentProperties.Model => "Model",
        ComponentProperties.Vendor => "Vendor",
        ComponentProperties.Description => "Description",
        ComponentProperties.Driver => "Driver",
        ComponentProperties.SerialNumber => "Serial",
        ComponentProperties.Uuid => "UUID",
        ComponentProperties.PciAddress => "PCI address",
        ComponentProperties.PciVendorId => "PCI id",
        ComponentProperties.CapacityBytes => "Capacity",
        ComponentProperties.DedicatedMemoryBytes => "Dedicated memory",
        ComponentProperties.SharedMemoryBytes => "Shared memory",
        ComponentProperties.PowerLimitWatts => "Power limit",
        ComponentProperties.InterfaceKind => "Type",
        ComponentProperties.LogicalProcessors => "Threads",
        ComponentProperties.PhysicalCores => "Cores",
        ComponentProperties.Key => "OS key",
        _ => key,
    };

    private static int Order(string key) => key switch
    {
        ComponentProperties.Model => 0,
        ComponentProperties.Vendor => 1,
        ComponentProperties.Description => 2,
        ComponentProperties.PhysicalCores => 3,
        ComponentProperties.LogicalProcessors => 4,
        ComponentProperties.CapacityBytes => 5,
        ComponentProperties.DedicatedMemoryBytes => 6,
        ComponentProperties.SharedMemoryBytes => 7,
        ComponentProperties.PowerLimitWatts => 8,
        ComponentProperties.InterfaceKind => 9,
        ComponentProperties.Driver => 10,
        ComponentProperties.PciAddress => 11,
        ComponentProperties.PciVendorId => 12,
        _ => 20,
    };

    private static string? Number(HardwareComponent component, string key, SensorUnit unit, ValueFormatter formatter) =>
        component.TryGetDouble(key, out var value) ? formatter.Format(value, unit).ToString() : null;

    private static string? PciId(HardwareComponent component)
    {
        var vendor = component.GetProperty(ComponentProperties.PciVendorId);
        var device = component.GetProperty(ComponentProperties.PciDeviceId);
        return vendor is null ? null : device is null ? vendor : string.Create(CultureInfo.InvariantCulture, $"{vendor}:{device}");
    }
}
