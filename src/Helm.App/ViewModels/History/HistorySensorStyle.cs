using Avalonia.Media;
using Helm.Core.Sensors;

namespace Helm.App.ViewModels.History;

/// <summary>
/// How any catalog sensor looks on the History page, read generically from its component kind and sensor kind, so
/// platform-specific sensors need no special case: title, colour and value-axis top.
/// </summary>
internal static class HistorySensorStyle
{
    /// <summary>The metric colour of the sensor's component kind (<see cref="MetricPalette.ForComponent"/>).</summary>
    public static Color ColorOf(SensorCatalog catalog, SensorDescriptor sensor, MetricPalette palette) =>
        palette.ForComponent(KindOf(catalog, sensor));

    /// <summary>
    /// "CPU · Total", "Memory · Used", "NVIDIA GeForce RTX 4090 · Utilization", "Ethernet · Receive": aggregate
    /// components by their kind, devices by their name.
    /// </summary>
    public static string TitleOf(SensorCatalog catalog, SensorDescriptor sensor)
    {
        catalog.TryGetComponent(sensor.Component, out var component);
        var owner = component?.Kind switch
        {
            ComponentKind.Cpu => "CPU",
            ComponentKind.Memory => "Memory",
            ComponentKind.Network => "Network",
            ComponentKind.Storage => "Storage",
            ComponentKind.System => "System",
            _ => component?.Name is { Length: > 0 } name ? name : sensor.Component.Value,
        };
        return owner + " · " + sensor.Name;
    }

    /// <summary>
    /// Top of the value axis: 100 for shares of a whole, the latest total for memory used, NaN (scale to the data)
    /// for everything else.
    /// </summary>
    public static double MaximumOf(SensorSnapshot snapshot, SensorDescriptor sensor)
    {
        if (sensor.Kind is SensorKind.Utilization or SensorKind.Level or SensorKind.Pressure)
        {
            return 100;
        }

        if (sensor.Role == SensorRole.MemoryUsed && snapshot.Get(SensorRole.MemoryTotal).TryGet(out var total) &&
            total > 0)
        {
            return total;
        }

        return double.NaN;
    }

    private static ComponentKind? KindOf(SensorCatalog catalog, SensorDescriptor sensor) =>
        catalog.TryGetComponent(sensor.Component, out var component) ? component.Kind : null;
}
