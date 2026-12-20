using System.Globalization;
using Avalonia;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Helm.Core.Sensors;

namespace Helm.App.ViewModels.Performance;

/// <summary>
/// A component in the Hardware page's sensor tree (tree by <see cref="HardwareComponent.Parent"/>): its sensors and
/// child components, expandable. The page flattens the tree into one virtualised list.
/// </summary>
public sealed partial class ComponentNodeViewModel : ObservableObject
{
    private readonly Action<ComponentNodeViewModel> _toggled;

    public ComponentNodeViewModel(HardwareComponent component, int depth, Action<ComponentNodeViewModel> toggled)
    {
        ArgumentNullException.ThrowIfNull(component);
        ArgumentNullException.ThrowIfNull(toggled);
        Component = component;
        Depth = depth;
        _toggled = toggled;
    }

    public HardwareComponent Component { get; }

    public string Name => Component.Name;

    public string Id => Component.Id.Value;

    /// <summary>Upper-case kind ("GPU", "CPU PACKAGE").</summary>
    public string KindText => KindLabel(Component.Kind);

    public int Depth { get; }

    public Thickness Indent => new(Depth * SensorRowViewModel.IndentStep, 0, 0, 0);

    public List<SensorRowViewModel> Sensors { get; } = [];

    public List<ComponentNodeViewModel> Children { get; } = [];

    /// <summary>"12 sensors" for this component alone.</summary>
    public string SensorCountText => Sensors.Count == 1
        ? "1 sensor"
        : Sensors.Count.ToString(CultureInfo.InvariantCulture) + " sensors";

    public bool HasContent => Sensors.Count > 0 || Children.Count > 0;

    [ObservableProperty]
    public partial bool IsExpanded { get; set; } = true;

    /// <summary>Arrow of the expander.</summary>
    public string Glyph => IsExpanded ? "▾" : "▸";

    /// <summary>A readable, upper-case label for a component kind.</summary>
    public static string KindLabel(ComponentKind kind) => kind switch
    {
        ComponentKind.System => "SYSTEM",
        ComponentKind.Cpu => "CPU",
        ComponentKind.CpuPackage => "CPU PACKAGE",
        ComponentKind.Memory => "MEMORY",
        ComponentKind.Gpu => "GPU",
        ComponentKind.Storage => "STORAGE",
        ComponentKind.Disk => "DISK",
        ComponentKind.Network => "NETWORK",
        ComponentKind.NetworkInterface => "NETWORK INTERFACE",
        ComponentKind.Battery => "BATTERY",
        ComponentKind.Mainboard => "MAINBOARD",
        ComponentKind.Cooler => "COOLER",
        ComponentKind.PowerSupply => "POWER SUPPLY",
        ComponentKind.ThermalZone => "THERMAL ZONE",
        _ => "OTHER",
    };

    [RelayCommand]
    private void Toggle() => IsExpanded = !IsExpanded;

    partial void OnIsExpandedChanged(bool value)
    {
        OnPropertyChanged(nameof(Glyph));
        _toggled(this);
    }
}
