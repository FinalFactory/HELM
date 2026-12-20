namespace Helm.Core.Sensors;

/// <summary>
/// Stable identifier of a hardware component, for example <c>cpu/0</c> or <c>gpu/pci-0000:01:00.0</c>.
/// Providers that describe the same physical component must use the same id; their sensors then
/// appear under one component. Use <see cref="ComponentIds"/> for the shared conventions.
/// </summary>
public readonly record struct ComponentId
{
    public ComponentId(string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        Value = value;
    }

    public string Value { get; }

    public override string ToString() => Value;
}

/// <summary>
/// Stable identifier of a sensor: <c>{component id}/{key}</c>, for example <c>cpu/0/core/3/utilization</c>.
/// Ids survive restarts and topology changes, so history and settings key on them.
/// </summary>
public readonly record struct SensorId
{
    public SensorId(string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        Value = value;
    }

    public string Value { get; }

    public static SensorId Create(ComponentId component, string key)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        return new SensorId(component.Value + "/" + key);
    }

    public override string ToString() => Value;
}

/// <summary>
/// Shared component id conventions. Two providers that follow these produce one merged component
/// (for example CPU load from the CPU source and CPU temperature from hwmon or SMC).
/// </summary>
public static class ComponentIds
{
    /// <summary>The machine as a whole; parent of every top-level component.</summary>
    public static ComponentId System { get; } = new("system");

    public static ComponentId Memory { get; } = new("memory");

    /// <summary>Aggregate network node; interfaces are its children.</summary>
    public static ComponentId Network { get; } = new("net");

    /// <summary>Aggregate storage node; disks are its children.</summary>
    public static ComponentId Storage { get; } = new("storage");

    /// <summary>
    /// All processors together: system-wide utilization, its breakdown and the average clock.
    /// Packages are its children.
    /// </summary>
    public static ComponentId Cpu { get; } = new("cpu");

    /// <summary>
    /// One CPU package (socket); single-socket machines have package 0. Per-logical-processor sensors use the key
    /// <c>core/{logical index}/…</c> on their package; per-physical-core sensors (RAPL core power) use
    /// <c>physical-core/{index}/…</c>. Package temperature and power from hwmon, SMC, EMI or vendor libraries attach
    /// here.
    /// </summary>
    public static ComponentId CpuPackage(int package) =>
        new(string.Create(CultureInfo.InvariantCulture, $"cpu/{package}"));

    /// <summary>GPU keyed by PCI address so vendor libraries and OS counters merge onto one component.</summary>
    public static ComponentId GpuByPci(PciAddress address) => new("gpu/pci-" + address.ToString());

    /// <summary>GPU fallback when no PCI address is known (integrated or virtual adapters).</summary>
    public static ComponentId GpuByKey(string platformKey) => new("gpu/" + Sanitize(platformKey));

    public static ComponentId Disk(string platformKey) => new("storage/" + Sanitize(platformKey));

    public static ComponentId NetworkInterface(string platformKey) => new("net/" + Sanitize(platformKey));

    public static ComponentId Battery(string platformKey) => new("battery/" + Sanitize(platformKey));

    /// <summary>Anything else (mainboard chips, thermal zones, PSUs): <c>{category}/{key}</c>.</summary>
    public static ComponentId Other(string category, string platformKey) =>
        new(Sanitize(category) + "/" + Sanitize(platformKey));

    /// <summary>
    /// Makes an OS-supplied name safe to use as one id segment: lower case, and every character other than
    /// ASCII letters, digits, <c>- _ . :</c> replaced with <c>_</c>.
    /// </summary>
    public static string Sanitize(string segment)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(segment);
        return string.Create(segment.Length, segment, static (span, source) =>
        {
            for (var i = 0; i < source.Length; i++)
            {
                var c = char.ToLowerInvariant(source[i]);
                span[i] = char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or ':' ? c : '_';
            }
        });
    }
}

/// <summary>PCI bus location, used to merge GPU data from different providers.</summary>
/// <param name="Domain">PCI segment. 32 bits, because Intel VMD and NVML use domains above 0xFFFF.</param>
public readonly record struct PciAddress(uint Domain, byte Bus, byte Device, byte Function)
{
    /// <summary>Linux sysfs notation, for example <c>0000:01:00.0</c> (domain at least 4 hex digits).</summary>
    public override string ToString() =>
        string.Create(CultureInfo.InvariantCulture, $"{Domain:x4}:{Bus:x2}:{Device:x2}.{Function:x1}");

    /// <summary>
    /// Parses <c>domain:bus:device.function</c> in hex: sysfs (<c>0000:01:00.0</c>, VMD <c>10000:01:00.0</c>) and
    /// NVML (<c>00000000:01:00.0</c>). Case-insensitive; surrounding whitespace is ignored. The one PCI address
    /// parser: backends must not write their own.
    /// </summary>
    /// <returns>False for malformed text or out-of-range parts (device above 31, function above 7).</returns>
    public static bool TryParse(ReadOnlySpan<char> text, out PciAddress address)
    {
        address = default;
        text = text.Trim();

        var firstColon = text.IndexOf(':');
        if (firstColon <= 0)
        {
            return false;
        }

        var rest = text[(firstColon + 1)..];
        var secondColon = rest.IndexOf(':');
        if (secondColon <= 0)
        {
            return false;
        }

        var tail = rest[(secondColon + 1)..];
        var dot = tail.IndexOf('.');
        if (dot <= 0)
        {
            return false;
        }

        var domainText = text[..firstColon];
        var busText = rest[..secondColon];
        var deviceText = tail[..dot];
        var functionText = tail[(dot + 1)..];

        if (domainText.Length > 8 || busText.Length > 2 || deviceText.Length > 2 || functionText.Length != 1 ||
            !TryHex(domainText, out var domain) || !TryHex(busText, out var bus) ||
            !TryHex(deviceText, out var device) || !TryHex(functionText, out var function) ||
            device > 31 || function > 7)
        {
            return false;
        }

        address = new PciAddress(domain, (byte)bus, (byte)device, (byte)function);
        return true;
    }

    private static bool TryHex(ReadOnlySpan<char> text, out uint value) =>
        uint.TryParse(text, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out value);
}

/// <summary>
/// Hands out component ids within one discovery and resolves collisions: <see cref="ComponentIds.Sanitize"/> maps
/// distinct OS keys such as <c>Eth 0</c> and <c>eth_0</c> to one id, and a duplicate sensor id would fault the whole
/// provider. A later claimant gets a stable <c>-2</c>, <c>-3</c>, … suffix, in the source's device order.
/// </summary>
public sealed class ComponentIdSet
{
    private readonly HashSet<ComponentId> _claimed = [];

    public ComponentId Claim(ComponentId candidate)
    {
        if (_claimed.Add(candidate))
        {
            return candidate;
        }

        for (var suffix = 2; ; suffix++)
        {
            var next = new ComponentId(string.Create(CultureInfo.InvariantCulture, $"{candidate.Value}-{suffix}"));
            if (_claimed.Add(next))
            {
                return next;
            }
        }
    }
}
