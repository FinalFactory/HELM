using System.Globalization;

namespace Helm.Platform.Windows.Providers;

/// <summary>Engine classes with their own sensor; all others only count towards overall utilization.</summary>
internal enum GpuEngineType : byte
{
    Other,
    ThreeD,
    Copy,
    VideoDecode,
    VideoEncode,
    Compute,
}

/// <summary>One parsed <c>\GPU Engine(*)</c> instance name.</summary>
internal readonly record struct GpuEngineInstance(ulong Luid, int Physical, int Engine, GpuEngineType Type);

/// <summary>
/// Parses the instance names of the <c>GPU Engine</c> and <c>GPU Adapter Memory</c> performance counters without
/// allocating. Pure functions so they are testable on any OS.
/// </summary>
/// <remarks>
/// Engine instances look like <c>pid_1234_luid_0x00000000_0x0001B1D7_phys_0_eng_3_engtype_Copy</c>, memory instances
/// like <c>luid_0x00000000_0x0001B1D7_phys_0</c>. The first hex number is the LUID's high part.
/// </remarks>
internal static class GpuInstanceNames
{
    /// <summary>Combines a LUID's parts the same way <see cref="TryParseAdapter"/> does.</summary>
    public static ulong CombineLuid(int highPart, uint lowPart) => ((ulong)(uint)highPart << 32) | lowPart;

    /// <summary>Parses <c>…luid_0x…_0x…_phys_N</c>; anything may follow (the engine part).</summary>
    public static bool TryParseAdapter(ReadOnlySpan<char> name, out ulong luid, out int physical) =>
        TryParseAdapter(name, out luid, out physical, out _);

    /// <summary>
    /// Parses the leading <c>pid_N_</c> of a per-process instance (<c>GPU Engine</c>, <c>GPU Process Memory</c>).
    /// Pid 0 is a real instance owner on some drivers (kernel work); a missing prefix is not.
    /// </summary>
    public static bool TryParseProcessId(ReadOnlySpan<char> name, out int processId)
    {
        processId = 0;
        if (!name.StartsWith("pid_", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var span = name[4..];
        var length = 0;
        while (length < span.Length && char.IsAsciiDigit(span[length]))
        {
            length++;
        }

        // Pids are DWORDs; HELM keeps them as int like every process API here.
        return length is > 0 and <= 10 && length < span.Length && span[length] == '_' &&
            int.TryParse(span[..length], NumberStyles.None, CultureInfo.InvariantCulture, out processId);
    }

    /// <summary>The driver's engine type name after <c>_engtype_</c> ("3D", "Copy", "Video Decode 1"), or empty.</summary>
    public static ReadOnlySpan<char> EngineTypeName(ReadOnlySpan<char> name)
    {
        const string Marker = "_engtype_";
        var index = name.LastIndexOf(Marker, StringComparison.OrdinalIgnoreCase);
        return index < 0 ? [] : name[(index + Marker.Length)..];
    }

    public static bool TryParseEngine(ReadOnlySpan<char> name, out GpuEngineInstance instance)
    {
        instance = default;
        if (!TryParseAdapter(name, out var luid, out var physical, out var rest) ||
            !TryTakePrefix(ref rest, "_eng_") ||
            !TryTakeNumber(ref rest, out var engine) ||
            !TryTakePrefix(ref rest, "_engtype_"))
        {
            return false;
        }

        instance = new GpuEngineInstance(luid, physical, engine, ClassifyEngineType(rest));
        return true;
    }

    /// <summary>
    /// Maps a driver-defined engine type name to a class. Drivers spell the same engine differently
    /// (<c>VideoDecode</c>, <c>Video Decode 1</c>, <c>Compute_0</c>), so trailing indexes, spaces and case are ignored.
    /// </summary>
    public static GpuEngineType ClassifyEngineType(ReadOnlySpan<char> engineType)
    {
        var type = engineType.TrimEnd("0123456789").TrimEnd(" _");
        if (type.Equals("3D", StringComparison.OrdinalIgnoreCase))
        {
            return GpuEngineType.ThreeD;
        }

        if (type.Equals("Copy", StringComparison.OrdinalIgnoreCase))
        {
            return GpuEngineType.Copy;
        }

        if (type.Equals("VideoDecode", StringComparison.OrdinalIgnoreCase) ||
            type.Equals("Video Decode", StringComparison.OrdinalIgnoreCase))
        {
            return GpuEngineType.VideoDecode;
        }

        if (type.Equals("VideoEncode", StringComparison.OrdinalIgnoreCase) ||
            type.Equals("Video Encode", StringComparison.OrdinalIgnoreCase))
        {
            return GpuEngineType.VideoEncode;
        }

        if (type.Equals("Compute", StringComparison.OrdinalIgnoreCase) ||
            type.Equals("Cuda", StringComparison.OrdinalIgnoreCase))
        {
            return GpuEngineType.Compute;
        }

        return GpuEngineType.Other;
    }

    private static bool TryParseAdapter(ReadOnlySpan<char> name, out ulong luid, out int physical,
        out ReadOnlySpan<char> rest)
    {
        luid = 0;
        physical = 0;
        rest = default;
        var start = name.IndexOf("luid_", StringComparison.Ordinal);
        if (start < 0)
        {
            return false;
        }

        var span = name[(start + 5)..];
        if (!TryTakeHex(ref span, out var high) ||
            !TryTakePrefix(ref span, "_") ||
            !TryTakeHex(ref span, out var low) ||
            !TryTakePrefix(ref span, "_phys_") ||
            !TryTakeNumber(ref span, out physical))
        {
            return false;
        }

        luid = ((ulong)high << 32) | low;
        rest = span;
        return true;
    }

    private static bool TryTakePrefix(ref ReadOnlySpan<char> span, ReadOnlySpan<char> prefix)
    {
        if (!span.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        span = span[prefix.Length..];
        return true;
    }

    private static bool TryTakeHex(ref ReadOnlySpan<char> span, out uint value)
    {
        value = 0;
        if (!TryTakePrefix(ref span, "0x"))
        {
            return false;
        }

        var length = 0;
        while (length < span.Length && char.IsAsciiHexDigit(span[length]))
        {
            length++;
        }

        if (length is 0 or > 8)
        {
            return false;
        }

        value = uint.Parse(span[..length], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture);
        span = span[length..];
        return true;
    }

    private static bool TryTakeNumber(ref ReadOnlySpan<char> span, out int value)
    {
        value = 0;
        var length = 0;
        while (length < span.Length && char.IsAsciiDigit(span[length]))
        {
            length++;
        }

        // Engine and adapter indexes are small; more than six digits is not a name this parser understands.
        if (length is 0 or > 6)
        {
            return false;
        }

        value = int.Parse(span[..length], NumberStyles.None, CultureInfo.InvariantCulture);
        span = span[length..];
        return true;
    }
}

/// <summary>
/// The parsed <c>GPU Engine</c> instance names of the previous collection. PDH lists the instances in the same order
/// from one collection to the next, so a name equal to the one at the same position is taken from here instead of
/// parsed again. After the first difference (a process started or exited) the rest of the pass is parsed and stored
/// anew. The buffers grow to the largest instance list seen; after that a pass allocates nothing.
/// </summary>
internal sealed class EngineNameCache
{
    private char[] _names = new char[8192];
    private Entry[] _entries = new Entry[128];
    private int _count;
    private int _writeEnd;
    private bool _matching;

    /// <summary>Instances in the last completed pass.</summary>
    public int Count => _count;

    /// <summary>Names of the current or last pass that had to be parsed.</summary>
    public int ParsedInPass { get; private set; }

    /// <summary>
    /// Parses the name at <paramref name="index"/> of the current pass, or takes it from the previous pass. Call with
    /// every index from 0 upwards, then <see cref="EndPass"/>.
    /// </summary>
    public bool TryParse(int index, ReadOnlySpan<char> name, out GpuEngineInstance instance) =>
        TryParse(index, name, out instance, out _);

    /// <summary>
    /// As <see cref="TryParse(int, ReadOnlySpan{char}, out GpuEngineInstance)"/>, also giving the owning process id
    /// (-1 when the name has no <c>pid_</c> prefix).
    /// </summary>
    public bool TryParse(int index, ReadOnlySpan<char> name, out GpuEngineInstance instance, out int processId)
    {
        if (index == 0)
        {
            _writeEnd = 0;
            _matching = true;
            ParsedInPass = 0;
        }

        if (_matching && index < _count)
        {
            ref readonly var entry = ref _entries[index];
            if (name.SequenceEqual(_names.AsSpan(entry.Start, entry.Length)))
            {
                _writeEnd = entry.Start + entry.Length;
                instance = entry.Instance;
                processId = entry.ProcessId;
                return entry.Valid;
            }
        }

        _matching = false;
        ParsedInPass++;
        var valid = GpuInstanceNames.TryParseEngine(name, out instance);
        if (!GpuInstanceNames.TryParseProcessId(name, out processId))
        {
            processId = -1;
        }

        Reserve(index + 1, _writeEnd + name.Length);
        name.CopyTo(_names.AsSpan(_writeEnd));
        _entries[index] = new Entry(_writeEnd, name.Length, instance, valid, processId);
        _writeEnd += name.Length;
        return valid;
    }

    /// <summary>Ends a pass over <paramref name="count"/> instances.</summary>
    public void EndPass(int count)
    {
        _count = count;
        if (count == 0)
        {
            ParsedInPass = 0;
        }
    }

    private void Reserve(int entries, int characters)
    {
        if (entries > _entries.Length)
        {
            Array.Resize(ref _entries, Math.Max(entries, _entries.Length * 2));
        }

        if (characters > _names.Length)
        {
            Array.Resize(ref _names, Math.Max(characters, _names.Length * 2));
        }
    }

    private readonly record struct Entry(int Start, int Length, GpuEngineInstance Instance, bool Valid, int ProcessId);
}
