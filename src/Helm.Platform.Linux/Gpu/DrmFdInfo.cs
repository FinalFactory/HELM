using Helm.Platform.Linux.IO;

namespace Helm.Platform.Linux.Gpu;

/// <summary>Kind of a DRM engine counter.</summary>
internal enum DrmEngineCounter : byte
{
    /// <summary>
    /// <c>drm-engine-&lt;name&gt;: &lt;n&gt; ns</c>: busy time (amdgpu, i915, msm, panfrost, v3d, …).
    /// </summary>
    Nanoseconds,

    /// <summary>
    /// <c>drm-cycles-&lt;name&gt;</c> with <c>drm-total-cycles-&lt;name&gt;</c>: busy GPU cycles against the cycles
    /// that passed (xe). Utilization is the ratio of their deltas.
    /// </summary>
    Cycles,
}

/// <summary>Where a DRM memory region lives, for Task Manager's dedicated/shared split.</summary>
internal enum DrmRegionKind : byte
{
    /// <summary>
    /// Not counted (amdgpu <c>cpu</c>: plain system memory not mapped for the GPU; xe <c>stolen</c>).
    /// </summary>
    Other,

    /// <summary>Video memory on the card: amdgpu/xe <c>vram*</c>, i915 <c>local*</c>.</summary>
    Dedicated,

    /// <summary>System memory the GPU maps: amdgpu/xe <c>gtt</c>, i915 <c>system*</c>, xe <c>system</c>.</summary>
    Shared,
}

/// <summary>
/// Interned names seen in <c>fdinfo</c> (devices by <c>drm-pdev</c>, engines, memory regions), so a parsed file refers
/// to them by index and a steady-state read allocates nothing. Grows only when a new name appears. Not thread-safe.
/// </summary>
internal sealed class DrmNameTable
{
    private readonly List<byte[]> _devices = [];
    private readonly List<byte[]> _engines = [];
    private readonly List<string> _engineDisplay = [];
    private readonly List<byte[]> _regions = [];
    private readonly List<DrmRegionKind> _regionKinds = [];

    public int DeviceCount => _devices.Count;

    public int EngineCount => _engines.Count;

    public string DeviceName(int index) => System.Text.Encoding.UTF8.GetString(_devices[index]);

    /// <summary>The engine name as the driver writes it ("gfx", "render", "rcs").</summary>
    public string EngineName(int index) => System.Text.Encoding.UTF8.GetString(_engines[index]);

    /// <summary>The engine in Task Manager's terms ("3D", "Copy", "VideoDecode"), or the driver's name.</summary>
    public string EngineDisplayName(int index) => _engineDisplay[index];

    public DrmRegionKind RegionKind(int index) => _regionKinds[index];

    public int Device(ReadOnlySpan<byte> name) => Intern(_devices, name);

    public int Engine(ReadOnlySpan<byte> name)
    {
        var index = Intern(_engines, name);
        if (index == _engineDisplay.Count)
        {
            _engineDisplay.Add(DisplayName(name));
        }

        return index;
    }

    public int Region(ReadOnlySpan<byte> name)
    {
        var index = Intern(_regions, name);
        if (index == _regionKinds.Count)
        {
            _regionKinds.Add(Classify(name));
        }

        return index;
    }

    /// <summary>
    /// Maps driver engine names to the engine types Windows uses. amdgpu: gfx, compute, dma, dec, enc, enc_1, jpeg,
    /// vpe; i915: render, copy, video, video-enhance, compute; xe: rcs, bcs, vcs, vecs, ccs. Others keep their name.
    /// </summary>
    internal static string DisplayName(ReadOnlySpan<byte> engine) => engine switch
    {
        _ when engine.SequenceEqual("gfx"u8) || engine.SequenceEqual("render"u8) || engine.SequenceEqual("rcs"u8) =>
            "3D",
        _ when engine.SequenceEqual("compute"u8) || engine.SequenceEqual("ccs"u8) => "Compute",
        _ when engine.SequenceEqual("dma"u8) || engine.SequenceEqual("copy"u8) || engine.SequenceEqual("bcs"u8) =>
            "Copy",
        _ when engine.SequenceEqual("dec"u8) || engine.SequenceEqual("video"u8) || engine.SequenceEqual("vcs"u8) =>
            "VideoDecode",
        _ when engine.StartsWith("enc"u8) => "VideoEncode",
        _ when engine.SequenceEqual("video-enhance"u8) || engine.SequenceEqual("vecs"u8) ||
            engine.SequenceEqual("vpe"u8) => "VideoProcessing",
        _ when engine.SequenceEqual("jpeg"u8) => "JPEG",
        _ => System.Text.Encoding.UTF8.GetString(engine),
    };

    internal static DrmRegionKind Classify(ReadOnlySpan<byte> region) =>
        region.StartsWith("vram"u8) || region.StartsWith("local"u8) ? DrmRegionKind.Dedicated
        : region.StartsWith("gtt"u8) || region.StartsWith("system"u8) ? DrmRegionKind.Shared
        : DrmRegionKind.Other;

    private static int Intern(List<byte[]> names, ReadOnlySpan<byte> name)
    {
        for (var i = 0; i < names.Count; i++)
        {
            if (name.SequenceEqual(names[i]))
            {
                return i;
            }
        }

        names.Add(name.ToArray());
        return names.Count - 1;
    }
}

/// <summary>
/// The DRM client usage of one descriptor, parsed from <c>{proc}/&lt;pid&gt;/fdinfo/&lt;fd&gt;</c> (kernel
/// Documentation/gpu/drm-usage-stats.rst). Reused between reads; capacities grow when needed.
/// </summary>
internal sealed class DrmClientUsage
{
    private const int InitialCapacity = 16;

    /// <summary>The file had <c>drm-driver</c>: it is a DRM client with usage statistics.</summary>
    public bool IsDrmClient;

    /// <summary>Device index in the <see cref="DrmNameTable"/> (by <c>drm-pdev</c>, else by driver name).</summary>
    public int Device;

    /// <summary>
    /// <c>drm-client-id</c>: unique per open of the device; descriptors from dup() or SCM_RIGHTS share it.
    /// </summary>
    public ulong ClientId;

    public bool HasClientId;

    public int EngineCount;
    public int[] Engines = new int[InitialCapacity];
    public DrmEngineCounter[] Counters = new DrmEngineCounter[InitialCapacity];

    /// <summary>Busy nanoseconds or busy cycles.</summary>
    public ulong[] Busy = new ulong[InitialCapacity];

    /// <summary>Total cycles (only for <see cref="DrmEngineCounter.Cycles"/>).</summary>
    public ulong[] TotalCycles = new ulong[InitialCapacity];

    /// <summary>
    /// <c>drm-engine-capacity-&lt;name&gt;</c>: how many engines of this type the counter sums (default 1).
    /// </summary>
    public uint[] Capacity = new uint[InitialCapacity];

    public int RegionCount;
    public int[] Regions = new int[InitialCapacity];
    public ulong[] RegionBytes = new ulong[InitialCapacity];

    /// <summary>Which key gave <see cref="RegionBytes"/>: 3 resident, 2 memory (legacy), 1 total.</summary>
    public byte[] RegionPriority = new byte[InitialCapacity];

    public void Reset()
    {
        IsDrmClient = false;
        Device = -1;
        ClientId = 0;
        HasClientId = false;
        EngineCount = 0;
        RegionCount = 0;
    }

    /// <summary>Sum of the regions of one kind, in bytes.</summary>
    public ulong MemoryBytes(DrmNameTable names, DrmRegionKind kind)
    {
        ulong sum = 0;
        for (var i = 0; i < RegionCount; i++)
        {
            if (names.RegionKind(Regions[i]) == kind)
            {
                sum += RegionBytes[i];
            }
        }

        return sum;
    }

    internal int EngineSlot(int engine)
    {
        for (var i = 0; i < EngineCount; i++)
        {
            if (Engines[i] == engine)
            {
                return i;
            }
        }

        if (EngineCount == Engines.Length)
        {
            var size = Engines.Length * 2;
            Array.Resize(ref Engines, size);
            Array.Resize(ref Counters, size);
            Array.Resize(ref Busy, size);
            Array.Resize(ref TotalCycles, size);
            Array.Resize(ref Capacity, size);
        }

        var slot = EngineCount++;
        Engines[slot] = engine;
        Counters[slot] = DrmEngineCounter.Nanoseconds;
        Busy[slot] = 0;
        TotalCycles[slot] = 0;
        Capacity[slot] = 1;
        return slot;
    }

    internal void SetRegion(int region, ulong bytes, byte priority)
    {
        for (var i = 0; i < RegionCount; i++)
        {
            if (Regions[i] == region)
            {
                if (priority > RegionPriority[i])
                {
                    RegionBytes[i] = bytes;
                    RegionPriority[i] = priority;
                }

                return;
            }
        }

        if (RegionCount == Regions.Length)
        {
            Array.Resize(ref Regions, Regions.Length * 2);
            Array.Resize(ref RegionBytes, Regions.Length);
            Array.Resize(ref RegionPriority, Regions.Length);
        }

        Regions[RegionCount] = region;
        RegionBytes[RegionCount] = bytes;
        RegionPriority[RegionCount] = priority;
        RegionCount++;
    }
}

/// <summary>
/// Parses DRM <c>fdinfo</c> (Documentation/gpu/drm-usage-stats.rst) without allocating in steady state. Keys:
/// <c>drm-driver</c> (required), <c>drm-pdev</c>, <c>drm-client-id</c>, <c>drm-engine-&lt;e&gt;: &lt;n&gt; ns</c>,
/// <c>drm-engine-capacity-&lt;e&gt;</c>, <c>drm-cycles-&lt;e&gt;</c> + <c>drm-total-cycles-&lt;e&gt;</c> (xe),
/// <c>drm-memory-&lt;region&gt;</c> (legacy, amdgpu before 6.11 / i915), <c>drm-total-&lt;region&gt;</c> and
/// <c>drm-resident-&lt;region&gt;</c> with optional <c>KiB</c>/<c>MiB</c> units. Per region the most specific key wins:
/// resident (in that memory now), then the legacy memory key, then total (allocated, possibly evicted). Shared,
/// active and purgeable figures are subsets and ignored. Unknown keys are ignored, so new drivers that follow the
/// document work; nouveau writes no engine keys (its clients show as "unknown").
/// </summary>
internal static class DrmFdInfoParser
{
    public static bool TryParse(ReadOnlySpan<byte> content, DrmNameTable names, DrmClientUsage usage)
    {
        ArgumentNullException.ThrowIfNull(names);
        ArgumentNullException.ThrowIfNull(usage);
        usage.Reset();
        ReadOnlySpan<byte> driver = default;
        var lines = new LineReader(content);
        while (lines.TryReadLine(out var line))
        {
            if (!line.StartsWith("drm-"u8))
            {
                continue;
            }

            var colon = line.IndexOf((byte)':');
            if (colon < 0)
            {
                continue;
            }

            var key = line[4..colon];
            var value = Ascii.Trim(line[(colon + 1)..]);
            if (key.SequenceEqual("driver"u8))
            {
                driver = value;
            }
            else if (key.SequenceEqual("pdev"u8))
            {
                if (!value.IsEmpty)
                {
                    usage.Device = names.Device(value);
                }
            }
            else if (key.SequenceEqual("client-id"u8))
            {
                usage.HasClientId = Ascii.TryParseUInt64(value, out usage.ClientId);
            }
            else if (key.StartsWith("engine-capacity-"u8))
            {
                if (Ascii.TryParseUInt64(value, out var capacity) && capacity is > 0 and <= 1024)
                {
                    usage.Capacity[usage.EngineSlot(names.Engine(key["engine-capacity-"u8.Length..]))] =
                        (uint)capacity;
                }
            }
            else if (key.StartsWith("engine-"u8))
            {
                // "<n> ns"; the unit is required by the document.
                if (TryParseNumberWithUnit(value, out var number, out var unit) && unit.SequenceEqual("ns"u8))
                {
                    var slot = usage.EngineSlot(names.Engine(key["engine-"u8.Length..]));
                    usage.Counters[slot] = DrmEngineCounter.Nanoseconds;
                    usage.Busy[slot] = number;
                }
            }
            else if (key.StartsWith("total-cycles-"u8))
            {
                if (Ascii.TryParseUInt64(value, out var total))
                {
                    var slot = usage.EngineSlot(names.Engine(key["total-cycles-"u8.Length..]));
                    usage.Counters[slot] = DrmEngineCounter.Cycles;
                    usage.TotalCycles[slot] = total;
                }
            }
            else if (key.StartsWith("cycles-"u8))
            {
                if (Ascii.TryParseUInt64(value, out var cycles))
                {
                    var slot = usage.EngineSlot(names.Engine(key["cycles-"u8.Length..]));
                    usage.Counters[slot] = DrmEngineCounter.Cycles;
                    usage.Busy[slot] = cycles;
                }
            }
            else if (TryMemoryKey(key, out var region, out var priority) &&
                     TryParseMemory(value, out var bytes))
            {
                usage.SetRegion(names.Region(region), bytes, priority);
            }
        }

        if (driver.IsEmpty)
        {
            usage.Reset();
            return false;
        }

        usage.IsDrmClient = true;
        if (usage.Device < 0)
        {
            // Platform GPUs (msm, panfrost, v3d) have no PCI device: one device per driver.
            usage.Device = names.Device(driver);
        }

        return true;
    }

    /// <summary>Memory value: "&lt;n&gt;", "&lt;n&gt; KiB" or "&lt;n&gt; MiB", in bytes.</summary>
    internal static bool TryParseMemory(ReadOnlySpan<byte> value, out ulong bytes)
    {
        bytes = 0;
        if (!TryParseNumberWithUnit(value, out var number, out var unit))
        {
            return false;
        }

        var scale = unit.IsEmpty ? 1UL
            : unit.SequenceEqual("KiB"u8) ? 1024UL
            : unit.SequenceEqual("MiB"u8) ? 1024UL * 1024
            : 0UL;
        if (scale == 0 || number > ulong.MaxValue / scale)
        {
            return false;
        }

        bytes = number * scale;
        return true;
    }

    private static bool TryMemoryKey(ReadOnlySpan<byte> key, out ReadOnlySpan<byte> region, out byte priority)
    {
        region = default;
        priority = 0;
        if (key.StartsWith("resident-"u8))
        {
            region = key["resident-"u8.Length..];
            priority = 3;
        }
        else if (key.StartsWith("memory-"u8))
        {
            region = key["memory-"u8.Length..];
            priority = 2;
        }
        else if (key.StartsWith("total-"u8))
        {
            region = key["total-"u8.Length..];
            priority = 1;
        }

        return !region.IsEmpty;
    }

    private static bool TryParseNumberWithUnit(ReadOnlySpan<byte> value, out ulong number, out ReadOnlySpan<byte> unit)
    {
        unit = default;
        var tokens = new TokenReader(value);
        if (!tokens.TryNextUInt64(out number))
        {
            return false;
        }

        if (tokens.TryNext(out var token))
        {
            unit = token;
            if (tokens.TryNext(out _))
            {
                return false;
            }
        }

        return true;
    }
}
