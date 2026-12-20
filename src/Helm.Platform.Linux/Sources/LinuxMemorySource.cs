using Helm.Core.Platform;
using Helm.Platform.Linux.IO;

namespace Helm.Platform.Linux.Sources;

/// <summary>
/// System memory from <c>/proc/meminfo</c>. "Used" is not reported: the core derives it as total minus
/// <c>MemAvailable</c>, which is what <c>free</c> and every modern Linux tool show.
/// </summary>
/// <remarks>
/// <see cref="MemoryReading.Cached"/> is <c>Cached + Buffers + SReclaimable</c>, the "buff/cache" column of
/// <c>free</c>: page cache, block device buffers and reclaimable kernel slab. Fields are supported only when the
/// kernel prints their keys (kernels before 3.14 have no <c>MemAvailable</c>; then available and used stay
/// unsupported rather than being estimated).
/// </remarks>
internal sealed class LinuxMemorySource : IMemorySource, IDisposable
{
    private const ulong BytesPerKibibyte = 1024;

    // The meminfo keys each reported field needs.
    private static readonly (Keys Keys, MemoryFields Field)[] FieldKeys =
    [
        (Keys.MemTotal, MemoryFields.Total),
        (Keys.MemAvailable, MemoryFields.Available),
        (Keys.Cached, MemoryFields.Cached),
        (Keys.SwapTotal, MemoryFields.SwapTotal),
        (Keys.SwapTotal | Keys.SwapFree, MemoryFields.SwapUsed),
        (Keys.CommittedAs, MemoryFields.CommitTotal),
        (Keys.CommitLimit, MemoryFields.CommitLimit),
    ];

    private readonly SysFile _meminfo;
    private readonly Keys _required;

    private LinuxMemorySource(SysFile meminfo, Keys present)
    {
        _meminfo = meminfo;
        SupportedFields = FieldsFor(present);
        _required = KeysFor(SupportedFields);
    }

    [Flags]
    private enum Keys
    {
        None = 0,
        MemTotal = 1 << 0,
        MemAvailable = 1 << 1,
        Buffers = 1 << 2,
        Cached = 1 << 3,
        SReclaimable = 1 << 4,
        SwapTotal = 1 << 5,
        SwapFree = 1 << 6,
        CommittedAs = 1 << 7,
        CommitLimit = 1 << 8,
    }

    public MemoryFields SupportedFields { get; }

    /// <summary>Opens <c>/proc/meminfo</c>, or returns null if it is unreadable or has no <c>MemTotal</c>.</summary>
    public static LinuxMemorySource? TryCreate(LinuxPlatformOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var meminfo = SysFile.TryOpen(Path.Combine(options.ProcRoot, "meminfo"));
        if (meminfo is null)
        {
            return null;
        }

        if (!meminfo.TryRead(out var content) || !Parse(content, out var values) ||
            (values.Present & Keys.MemTotal) == 0)
        {
            meminfo.Dispose();
            return null;
        }

        return new LinuxMemorySource(meminfo, values.Present);
    }

    public bool TryRead(out MemoryReading reading)
    {
        reading = default;
        // A key that was there at discovery and is missing now means a truncated read: report nothing, not zero.
        if (!_meminfo.TryRead(out var content) || !Parse(content, out var values) ||
            (values.Present & _required) != _required)
        {
            return false;
        }

        reading.Total = values.MemTotal;
        reading.Available = values.MemAvailable;
        reading.Cached = values.Cached + values.Buffers + values.SReclaimable;
        reading.SwapTotal = values.SwapTotal;
        reading.SwapUsed = values.SwapFree <= values.SwapTotal ? values.SwapTotal - values.SwapFree : 0;
        reading.CommitTotal = values.CommittedAs;
        reading.CommitLimit = values.CommitLimit;
        return true;
    }

    public void Dispose() => _meminfo.Dispose();

    private static MemoryFields FieldsFor(Keys present)
    {
        var fields = MemoryFields.None;
        foreach (var (keys, field) in FieldKeys)
        {
            if ((present & keys) == keys)
            {
                fields |= field;
            }
        }

        return fields;
    }

    // Buffers and SReclaimable are optional parts of Cached, so only the keys a supported field needs are required.
    private static Keys KeysFor(MemoryFields fields)
    {
        var required = Keys.MemTotal;
        foreach (var (keys, field) in FieldKeys)
        {
            if ((fields & field) != 0)
            {
                required |= keys;
            }
        }

        return required;
    }

    /// <summary>Parses the keys HELM uses. Lines look like <c>MemTotal:       64626352 kB</c>.</summary>
    private static bool Parse(ReadOnlySpan<byte> content, out Values values)
    {
        values = default;
        var lines = new LineReader(content);
        while (lines.TryReadLine(out var line))
        {
            var colon = line.IndexOf((byte)':');
            if (colon <= 0)
            {
                continue;
            }

            var key = line[..colon];
            var target = KeyOf(key);
            if (target == Keys.None)
            {
                continue;
            }

            var tokens = new TokenReader(line[(colon + 1)..]);
            if (!tokens.TryNextUInt64(out var amount))
            {
                continue;
            }

            // Every key used here is in kB (KiB); a line without the unit would be a different format.
            if (!tokens.TryNext(out var unit) || !unit.SequenceEqual("kB"u8))
            {
                continue;
            }

            values.Set(target, amount * BytesPerKibibyte);
        }

        return values.Present != Keys.None;
    }

    private static Keys KeyOf(ReadOnlySpan<byte> key)
    {
        if (key.SequenceEqual("MemTotal"u8))
        {
            return Keys.MemTotal;
        }

        if (key.SequenceEqual("MemAvailable"u8))
        {
            return Keys.MemAvailable;
        }

        if (key.SequenceEqual("Buffers"u8))
        {
            return Keys.Buffers;
        }

        if (key.SequenceEqual("Cached"u8))
        {
            return Keys.Cached;
        }

        if (key.SequenceEqual("SReclaimable"u8))
        {
            return Keys.SReclaimable;
        }

        if (key.SequenceEqual("SwapTotal"u8))
        {
            return Keys.SwapTotal;
        }

        if (key.SequenceEqual("SwapFree"u8))
        {
            return Keys.SwapFree;
        }

        if (key.SequenceEqual("Committed_AS"u8))
        {
            return Keys.CommittedAs;
        }

        return key.SequenceEqual("CommitLimit"u8) ? Keys.CommitLimit : Keys.None;
    }

    private struct Values
    {
        public Keys Present;
        public ulong MemTotal, MemAvailable, Buffers, Cached, SReclaimable, SwapTotal, SwapFree, CommittedAs,
            CommitLimit;

        public void Set(Keys key, ulong bytes)
        {
            Present |= key;
            switch (key)
            {
                case Keys.MemTotal: MemTotal = bytes; break;
                case Keys.MemAvailable: MemAvailable = bytes; break;
                case Keys.Buffers: Buffers = bytes; break;
                case Keys.Cached: Cached = bytes; break;
                case Keys.SReclaimable: SReclaimable = bytes; break;
                case Keys.SwapTotal: SwapTotal = bytes; break;
                case Keys.SwapFree: SwapFree = bytes; break;
                case Keys.CommittedAs: CommittedAs = bytes; break;
                case Keys.CommitLimit: CommitLimit = bytes; break;
            }
        }
    }
}
