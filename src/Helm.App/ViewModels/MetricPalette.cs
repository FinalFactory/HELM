using Avalonia.Media;
using Avalonia.Media.Immutable;
using Helm.Core.Sensors;
using Helm.Runtime.Settings;

namespace Helm.App.ViewModels;

/// <summary>
/// The fixed colour of each metric (spec section 4: one colour per metric everywhere) and the accent, with the
/// user's overrides from <see cref="DisplaySettings"/> applied. Defaults equal the tokens in Styles/Tokens.axaml.
/// </summary>
public sealed class MetricPalette
{
    public static readonly Color DefaultCpu = Color.Parse("#4FD1E0");
    public static readonly Color DefaultMemory = Color.Parse("#A78BFA");
    public static readonly Color DefaultGpu = Color.Parse("#F2B45A");
    public static readonly Color DefaultNetwork = Color.Parse("#5FD39A");
    public static readonly Color DefaultDisk = Color.Parse("#6BA6FF");
    public static readonly Color DefaultAccent = Color.Parse("#4FD1E0");

    /// <summary>Text.Secondary (#9AA6B8): components without a metric colour stay neutral (spec rule 1).</summary>
    public static readonly Color Neutral = Color.Parse("#9AA6B8");

    public MetricPalette(DisplaySettings? display = null)
    {
        Cpu = Pick(display, "cpu", DefaultCpu);
        Memory = Pick(display, "memory", DefaultMemory);
        Gpu = Pick(display, "gpu", DefaultGpu);
        Network = Pick(display, "network", DefaultNetwork);
        Disk = Pick(display, "disk", DefaultDisk);
        Accent = display is not null && Color.TryParse(display.Accent, out var accent) ? accent : DefaultAccent;
    }

    public Color Cpu { get; }
    public Color Memory { get; }
    public Color Gpu { get; }
    public Color Network { get; }
    public Color Disk { get; }
    public Color Accent { get; }

    /// <summary>
    /// The metric colour of a component kind: CPU, memory, GPU, network and storage have one each (aggregate and device
    /// alike); boards, batteries, thermal zones and everything else are <see cref="Neutral"/>.
    /// </summary>
    public Color ForComponent(ComponentKind? kind) => kind switch
    {
        ComponentKind.Cpu or ComponentKind.CpuPackage => Cpu,
        ComponentKind.Memory => Memory,
        ComponentKind.Gpu => Gpu,
        ComponentKind.Network or ComponentKind.NetworkInterface => Network,
        ComponentKind.Storage or ComponentKind.Disk => Disk,
        _ => Neutral,
    };

    public static IBrush Brush(Color color) => new ImmutableSolidColorBrush(color);

    private static Color Pick(DisplaySettings? display, string key, Color fallback) =>
        display is not null && display.MetricColors.TryGetValue(key, out var text) && Color.TryParse(text, out var color)
            ? color
            : fallback;
}
