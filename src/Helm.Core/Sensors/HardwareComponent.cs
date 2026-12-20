namespace Helm.Core.Sensors;

/// <remarks>Append new members at the end: values are persisted.</remarks>
public enum ComponentKind : byte
{
    System,

    /// <summary>All processors together (<see cref="ComponentIds.Cpu"/>).</summary>
    Cpu,

    /// <summary>One socket (<see cref="ComponentIds.CpuPackage"/>).</summary>
    CpuPackage,
    Memory,
    Gpu,
    Storage,
    Disk,
    Network,
    NetworkInterface,
    Battery,
    Mainboard,
    Cooler,
    PowerSupply,
    ThermalZone,
    Other,
}

/// <summary>
/// A physical or logical part of the machine that sensors belong to. Components form a tree through
/// <see cref="Parent"/>. Static facts (model name, driver, capacity) live in <see cref="Properties"/>,
/// not in sensors.
/// </summary>
public sealed class HardwareComponent
{
    internal HardwareComponent(ComponentId id, ComponentKind kind, string name, ComponentId? parent,
        IReadOnlyDictionary<string, string> properties)
    {
        Id = id;
        Kind = kind;
        Name = name;
        Parent = parent;
        Properties = properties;
    }

    public ComponentId Id { get; }
    public ComponentKind Kind { get; }
    public string Name { get; }

    /// <summary>Parent component, or null for <see cref="ComponentIds.System"/> and orphans.</summary>
    public ComponentId? Parent { get; }

    /// <summary>Static facts; well-known keys and formats are in <see cref="ComponentProperties"/>.</summary>
    public IReadOnlyDictionary<string, string> Properties { get; }

    public string? GetProperty(string key) => Properties.TryGetValue(key, out var value) ? value : null;

    /// <summary>Reads an integer property such as <see cref="ComponentProperties.CapacityBytes"/>.</summary>
    public bool TryGetUInt64(string key, out ulong value)
    {
        value = 0;
        return Properties.TryGetValue(key, out var text) &&
            ulong.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out value);
    }

    /// <summary>Reads a number property such as <see cref="ComponentProperties.PowerLimitWatts"/>.</summary>
    public bool TryGetDouble(string key, out double value)
    {
        if (Properties.TryGetValue(key, out var text) &&
            double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed))
        {
            value = parsed;
            return true;
        }

        value = double.NaN;
        return false;
    }

    /// <summary>Reads <see cref="ComponentProperties.PciAddress"/>.</summary>
    public bool TryGetPciAddress(out PciAddress address)
    {
        address = default;
        return Properties.TryGetValue(ComponentProperties.PciAddress, out var text) &&
            Sensors.PciAddress.TryParse(text, out address);
    }

    public override string ToString() => $"{Name} ({Id})";
}

/// <summary>
/// What a provider declares about a component during discovery. Several providers may declare the same
/// <see cref="Id"/>: the first full declaration's kind, name and parent win, and properties are merged.
/// </summary>
public readonly record struct ComponentInfo(
    ComponentId Id,
    ComponentKind Kind,
    string Name,
    ComponentId? Parent = null,
    IReadOnlyDictionary<string, string>? Properties = null)
{
    /// <summary>
    /// True when the provider only attaches sensors to a component that another provider describes better (hwmon
    /// temperatures on <c>cpu/0</c>, PSI on <c>memory</c>). Its kind, name and parent are used only until a full
    /// declaration from any provider arrives, regardless of provider order.
    /// </summary>
    public bool IsReference { get; init; }
}
