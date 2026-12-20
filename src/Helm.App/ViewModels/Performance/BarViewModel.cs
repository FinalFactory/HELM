using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using Helm.Core.Sensors;

namespace Helm.App.ViewModels.Performance;

/// <summary>A titled group of percentage bars (CPU time breakdown, GPU engines).</summary>
public sealed class BarGroupViewModel
{
    public BarGroupViewModel(string title, IReadOnlyList<BarViewModel> rows, IBrush fill)
    {
        ArgumentNullException.ThrowIfNull(title);
        ArgumentNullException.ThrowIfNull(rows);
        Title = title.ToUpperInvariant();
        Rows = rows;
        foreach (var row in rows)
        {
            row.Fill = fill;
        }
    }

    /// <summary>Upper-case micro label.</summary>
    public string Title { get; }

    public IReadOnlyList<BarViewModel> Rows { get; }

    public void Update(SensorSnapshot snapshot, PageFormatter formatter)
    {
        foreach (var row in Rows)
        {
            row.Update(snapshot, formatter);
        }
    }
}

/// <summary>One percentage as a label, a value and a thin inline bar.</summary>
public sealed partial class BarViewModel(string label, SensorDescriptor sensor) : ObservableObject
{
    public string Label { get; } = label;

    public SensorDescriptor Sensor { get; } = sensor;

    /// <summary>The device's metric colour.</summary>
    public IBrush? Fill { get; internal set; }

    [ObservableProperty]
    public partial string Value { get; private set; } = SensorFormatter.NotAvailable;

    /// <summary>0–1; an unavailable value draws an empty bar next to a dash.</summary>
    [ObservableProperty]
    public partial double Fraction { get; private set; }

    public void Update(SensorSnapshot snapshot, PageFormatter formatter)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(formatter);
        var value = snapshot[Sensor];
        Value = formatter.Format(value, Sensor).ToString();
        Fraction = value.TryGet(out var v) ? Math.Clamp(v / 100, 0, 1) : 0;
    }
}

/// <summary>One logical processor in the per-core list: load with an inline bar, and its clock when known.</summary>
public sealed partial class CoreViewModel(string label, SensorDescriptor load, SensorDescriptor? clock) : ObservableObject
{
    public string Label { get; } = label;

    public SensorDescriptor Load { get; } = load;

    public SensorDescriptor? Clock { get; } = clock;

    /// <summary>The device's metric colour.</summary>
    public IBrush? Fill { get; init; }

    [ObservableProperty]
    public partial string LoadText { get; private set; } = SensorFormatter.NotAvailable;

    [ObservableProperty]
    public partial string ClockText { get; private set; } = SensorFormatter.NotAvailable;

    [ObservableProperty]
    public partial double Fraction { get; private set; }

    /// <summary>Updates the texts and returns the load in percent (NaN when unavailable) for the heat strip.</summary>
    public double Update(SensorSnapshot snapshot, PageFormatter formatter)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(formatter);
        var load = snapshot[Load];
        LoadText = formatter.Format(load, Load).ToString();
        ClockText = formatter.Format(Clock is null ? SensorValue.Unavailable : snapshot[Clock], Clock).ToString();
        Fraction = load.TryGet(out var v) ? Math.Clamp(v / 100, 0, 1) : 0;
        return load.Raw;
    }
}
