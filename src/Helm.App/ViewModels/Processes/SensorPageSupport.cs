using System.Text;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using Helm.App.Formatting;
using Helm.App.Graphs;
using Helm.Core.History;
using Helm.Core.Sensors;
using Helm.Runtime;
using Helm.Runtime.Settings;

namespace Helm.App.ViewModels.Processes;

/// <summary>Small helpers the device pages share.</summary>
internal static class SensorPageSupport
{
    /// <summary>
    /// What a page shows instead of "not available" before the session's first sample (an in-process session starts
    /// sampling after the window shows): nothing is known yet, so nothing is claimed.
    /// </summary>
    public const string Collecting = "Collecting …";

    private const string Separator = " · ";

    /// <summary>The session has not delivered its first sample: the catalog is still empty.</summary>
    public static bool IsCollecting(SensorCatalog catalog) => catalog.Sensors.Count == 0;

    /// <summary>The component's sensors other than <paramref name="shown"/>: platform-specific extras.</summary>
    public static SensorDescriptor[] Others(SensorCatalog catalog, ComponentId component,
        params ReadOnlySpan<SensorDescriptor?> shown)
    {
        var others = new List<SensorDescriptor>();
        foreach (var sensor in catalog.GetSensors(component))
        {
            var isShown = false;
            foreach (var candidate in shown)
            {
                if (ReferenceEquals(candidate, sensor))
                {
                    isShown = true;
                    break;
                }
            }

            if (!isShown)
            {
                others.Add(sensor);
            }
        }

        return [.. others];
    }

    /// <summary>"Read operations 120 /s · Write operations 4 /s"; empty when there are none.</summary>
    public static string FormatLine(SensorSnapshot snapshot, IReadOnlyList<SensorDescriptor> sensors,
        ValueFormatter formatter)
    {
        if (sensors.Count == 0)
        {
            return "";
        }

        var text = new StringBuilder();
        foreach (var sensor in sensors)
        {
            if (text.Length > 0)
            {
                text.Append(Separator);
            }

            text.Append(sensor.Name).Append(' ').Append(formatter.Format(snapshot[sensor], sensor).ToString());
        }

        return text.ToString();
    }

    /// <summary>The non-empty parts joined by " · ".</summary>
    public static string Join(string first, string second) =>
        first.Length == 0 ? second : second.Length == 0 ? first : first + Separator + second;

    public static SensorValue Value(SensorSnapshot snapshot, SensorDescriptor? sensor) =>
        sensor is null ? SensorValue.Unavailable : snapshot[sensor];
}

/// <summary>
/// Keeps on-demand (<see cref="SensorCost.High"/>) sensors sampled while a page shows them
/// (<see cref="IHelmSession.RequestSensor"/>), and releases them when it does not.
/// </summary>
internal sealed class SensorRequests(IHelmSession session)
{
    private readonly Dictionary<SensorId, IDisposable> _tokens = [];

    public int Count => _tokens.Count;

    public void Set(IEnumerable<SensorDescriptor> sensors)
    {
        var wanted = new HashSet<SensorId>();
        foreach (var sensor in sensors)
        {
            if (sensor.Cost == SensorCost.High)
            {
                wanted.Add(sensor.Id);
            }
        }

        foreach (var (id, token) in _tokens.ToArray())
        {
            if (!wanted.Contains(id))
            {
                token.Dispose();
                _tokens.Remove(id);
            }
        }

        foreach (var id in wanted)
        {
            if (!_tokens.ContainsKey(id))
            {
                _tokens[id] = session.RequestSensor(id);
            }
        }
    }
}

/// <summary>
/// A platform-specific sensor shown generically: label, value and a last-minute sparkline (Linux PSI pressure,
/// anything a backend adds to a device page's component).
/// </summary>
public sealed partial class SensorTileViewModel : ObservableObject
{
    internal SensorTileViewModel(SensorDescriptor sensor, IHistoryReader history, Color color)
    {
        Descriptor = sensor;
        Sensor = sensor.Id;
        Label = sensor.Name.ToUpperInvariant();
        History = history;
        Color = color;
        // Shares (pressure, utilization) have a fixed 0–100 scale, so a quiet signal does not look busy.
        SparkMaximum = sensor.Unit == SensorUnit.Percent ? 100 : double.NaN;
    }

    internal SensorDescriptor Descriptor { get; }

    public SensorId Sensor { get; }

    public string Label { get; }

    public IHistoryReader History { get; }

    public Color Color { get; }

    public double SparkMaximum { get; }

    [ObservableProperty]
    public partial string Value { get; private set; } = SensorFormatter.NotAvailable;

    [ObservableProperty]
    public partial string Unit { get; private set; } = "";

    [ObservableProperty]
    public partial DateTimeOffset Now { get; private set; }

    internal void Update(SensorSnapshot snapshot, ValueFormatter formatter, DateTimeOffset now)
    {
        var value = formatter.Format(snapshot[Descriptor], Descriptor);
        Value = value.Number;
        Unit = value.Unit;
        Now = now;
    }
}
