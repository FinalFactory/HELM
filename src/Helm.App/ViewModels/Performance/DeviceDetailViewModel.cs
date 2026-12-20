using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using Helm.Core.Sensors;

namespace Helm.App.ViewModels.Performance;

/// <summary>
/// The right side of the Performance page for the selected device: a main graph (with the per-thread heat strip for
/// the CPU), secondary graphs with one unit each, static facts, live figures, percentage bar groups (CPU breakdown,
/// GPU engines), the per-core list, and every further sensor of the device under "More sensors", so platform-specific
/// sensors appear without special-casing. Built by <see cref="DeviceDetailFactory"/> once per catalog.
/// </summary>
public sealed partial class DeviceDetailViewModel : ObservableObject
{
    private readonly PageFormatter _formatter;
    private readonly double[] _loads;

    internal DeviceDetailViewModel(DeviceItemViewModel device, string description, GraphPanelViewModel main,
        IReadOnlyList<GraphPanelViewModel> graphs, IReadOnlyList<FactViewModel> facts,
        IReadOnlyList<FigureViewModel> figures, IReadOnlyList<BarGroupViewModel> barGroups,
        IReadOnlyList<CoreViewModel> cores, IReadOnlyList<SensorRowViewModel> moreSensors,
        IReadOnlyList<SensorId> onDemand, PageFormatter formatter)
    {
        Device = device;
        Description = description;
        Main = main;
        Graphs = graphs;
        Facts = facts;
        Figures = figures;
        BarGroups = barGroups;
        Cores = cores;
        MoreSensors = moreSensors;
        OnDemand = onDemand;
        _formatter = formatter;
        _loads = new double[cores.Count];
    }

    public DeviceItemViewModel Device { get; }

    public DeviceKind Kind => Device.Kind;

    /// <summary>Upper-case micro label of the main panel ("CPU · UTILIZATION").</summary>
    public string Title => Device.Label + " · " + Main.Title;

    public string Name => Device.Name;

    /// <summary>Static summary under the name ("16 cores · 32 threads", the adapter description).</summary>
    public string Description { get; }

    public Color Color => Device.Color;

    public IBrush Brush => Device.Brush;

    public GraphContext Context => Device.Context;

    public GraphPanelViewModel Main { get; }

    /// <summary>Secondary graphs, one unit each.</summary>
    public IReadOnlyList<GraphPanelViewModel> Graphs { get; }

    /// <summary>Static facts from the component properties.</summary>
    public IReadOnlyList<FactViewModel> Facts { get; }

    /// <summary>Live values that are not graphed (swap of total, link speed, other clocks).</summary>
    public IReadOnlyList<FigureViewModel> Figures { get; }

    public IReadOnlyList<BarGroupViewModel> BarGroups { get; }

    /// <summary>Per logical processor (CPU only).</summary>
    public IReadOnlyList<CoreViewModel> Cores { get; }

    /// <summary>Every sensor of the device that no section above shows.</summary>
    public IReadOnlyList<SensorRowViewModel> MoreSensors { get; }

    /// <summary>On-demand sensors of the device; the page requests them while the device is selected.</summary>
    public IReadOnlyList<SensorId> OnDemand { get; }

    public bool HasGraphs => Graphs.Count > 0;

    /// <summary>Two graphs per row; a single one takes the full width.</summary>
    public int GraphColumns => Graphs.Count == 1 ? 1 : 2;

    public bool HasFacts => Facts.Count > 0 || Figures.Count > 0;

    public bool HasBars => BarGroups.Count > 0;

    public bool HasCores => Cores.Count > 0;

    public bool HasMoreSensors => MoreSensors.Count > 0;

    /// <summary>The side panel next to the graphs has something to show.</summary>
    public bool HasSide => HasFacts || HasBars;

    [ObservableProperty]
    public partial IReadOnlyList<double> CoreLoads { get; private set; } = [];

    /// <summary>The device's headline sub-line.</summary>
    [ObservableProperty]
    public partial string Detail { get; private set; } = SensorFormatter.NotAvailable;

    public void Update(SensorSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        Main.Update(snapshot);
        foreach (var graph in Graphs)
        {
            graph.Update(snapshot);
        }

        foreach (var figure in Figures)
        {
            figure.Update(snapshot);
        }

        foreach (var group in BarGroups)
        {
            group.Update(snapshot, _formatter);
        }

        if (Cores.Count > 0)
        {
            for (var i = 0; i < Cores.Count; i++)
            {
                _loads[i] = Cores[i].Update(snapshot, _formatter);
            }

            // The heat strip redraws when the list instance changes; a copy per sample is 32 doubles.
            CoreLoads = [.. _loads];
        }

        foreach (var row in MoreSensors)
        {
            row.Refresh(snapshot[row.Sensor], _formatter);
        }

        Detail = Device.Sub;
    }
}
