using Helm.Core.Sensors;
using Helm.Platform.Linux.IO;

namespace Helm.Platform.Linux.Providers;

/// <summary>
/// GPU load, VRAM and clocks from the DRM device attributes that amdgpu exposes under
/// <c>/sys/class/drm/cardN/device/</c>. GPUs are keyed by PCI address, so these sensors merge with the hwmon
/// sensors of the same GPU. Only attributes that exist and read successfully are declared.
/// </summary>
/// <remarks>
/// Registered even without such a GPU: every <see cref="HwmonProvider.RescanInterval"/> the <c>cardN</c> entries are
/// compared with those seen at discovery, so an eGPU or a driver loaded later is picked up, and a removed card is
/// dropped (<see cref="SampleStatus.TopologyChanged"/>).
/// </remarks>
internal sealed class DrmGpuProvider : ISensorProvider
{
    // cardN is the GPU; cardN-<connector> entries are its outputs and renderDN the render node.
    private static readonly SysfsEntryFilter IsCardFilter = IsCard;

    private readonly LinuxPlatformOptions _options;
    private readonly DeviceLinkResolver _resolve;
    private readonly SysfsClassWatch _watch;
    private Gpu[] _gpus = [];

    public DrmGpuProvider(LinuxPlatformOptions options, DeviceLinkResolver? resolve = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options;
        _resolve = resolve ?? SysfsLinks.Default;
        _watch = new SysfsClassWatch(ClassDirectory(options), HwmonProvider.RescanInterval, IsCardFilter);
    }

    public string Name => "linux.drm";

    public TimeSpan MinimumInterval => TimeSpan.Zero;

    public static string ClassDirectory(LinuxPlatformOptions options) => Path.Join(options.SysRoot, "class", "drm");

    public void Discover(ISensorRegistrar registrar)
    {
        ArgumentNullException.ThrowIfNull(registrar);
        Release();
        _watch.Snapshot();
        var gpus = new List<Gpu>();
        try
        {
            foreach (var card in Cards(_options))
            {
                var device = Path.Join(card, "device");
                var devicePath = _resolve(device);
                if (devicePath is null ||
                    !PciAddress.TryParse(SysfsLinks.LastSegment(devicePath), out var address))
                {
                    continue;
                }

                var unreadable = new List<string>();
                var gpu = Gpu.Open(device, unreadable);
                if (unreadable.Count > 0)
                {
                    // Usual on APUs (no dedicated VRAM) and GPUs with fixed clocks (EOPNOTSUPP, EINVAL).
                    registrar.AddDiagnostic($"DRM {SysfsLinks.LastSegment(card)} ({address}): " +
                        $"{string.Join(", ", unreadable)} exist but cannot be read; not offered.");
                }

                if (gpu is null)
                {
                    continue;
                }

                gpus.Add(gpu);
                var driverPath = _resolve(Path.Join(device, "driver"));
                var id = SharedComponents.DeclareGpu(registrar, address, device,
                    driverPath is null ? "drm" : SysfsLinks.LastSegment(driverPath));
                for (var i = 0; i < Attributes.Length; i++)
                {
                    if (gpu.Files[i] is not null)
                    {
                        var attribute = Attributes[i];
                        gpu.Handles[i] = registrar.AddSensor(new SensorInfo(id, attribute.Key, attribute.Name,
                            attribute.Kind, attribute.Role));
                    }
                }
            }
        }
        catch
        {
            foreach (var gpu in gpus)
            {
                gpu.Dispose();
            }

            throw;
        }

        _gpus = [.. gpus];
    }

    public SampleStatus Sample(SensorWriter writer, in SampleContext context)
    {
        if (_watch.IsDue(context) && !context.IsFirstSample && _watch.HasChanged())
        {
            return SampleStatus.TopologyChanged;
        }

        var read = 0;
        var failed = 0;
        foreach (var gpu in _gpus)
        {
            // Reading these attributes resumes a runtime-suspended GPU on older kernels; a sleeping GPU stays
            // asleep and its values stay unavailable.
            if (gpu.Suspend is { } probe && probe.IsSuspended())
            {
                continue;
            }

            for (var i = 0; i < Attributes.Length; i++)
            {
                if (gpu.Files[i] is not { } file)
                {
                    continue;
                }

                if (file.TryRead(out var content) && TryParse(Attributes[i].Format, content, out var value))
                {
                    writer.Set(gpu.Handles[i], value);
                    read++;
                }
                else
                {
                    failed++;
                }
            }
        }

        return read == 0 && failed > 0 ? SampleStatus.Failed : SampleStatus.Ok;
    }

    public void Dispose() => Release();

    /// <summary>
    /// The current level of a <c>pp_dpm_*</c> table in hertz: the line marked with <c>*</c>, for example
    /// <c>1: 1900Mhz *</c>.
    /// </summary>
    internal static bool TryParseDpmClock(ReadOnlySpan<byte> content, out double hertz)
    {
        hertz = double.NaN;
        var lines = new LineReader(content);
        while (lines.TryReadLine(out var line))
        {
            if (line.IndexOf((byte)'*') < 0)
            {
                continue;
            }

            var tokens = new TokenReader(line);
            if (!tokens.TryNext(out _) || !tokens.TryNext(out var clock))
            {
                return false;
            }

            // amdgpu prints "Mhz"; accept any case of the unit.
            if (clock.Length < 4 || !Ascii.TryParseDouble(clock[..^3], out var megahertz) ||
                (clock[^3] | 0x20) != 'm' || (clock[^2] | 0x20) != 'h' || (clock[^1] | 0x20) != 'z')
            {
                return false;
            }

            hertz = megahertz * 1e6;
            return true;
        }

        return false;
    }

    private static bool TryParse(ValueFormat format, ReadOnlySpan<byte> content, out double value)
    {
        value = double.NaN;
        switch (format)
        {
            case ValueFormat.Integer:
                if (!Ascii.TryParseUInt64(Ascii.Trim(content), out var integer))
                {
                    return false;
                }

                value = integer;
                return true;
            case ValueFormat.DpmClock:
                return TryParseDpmClock(content, out value);
            default:
                return false;
        }
    }

    private static IEnumerable<string> Cards(LinuxPlatformOptions options)
    {
        var root = ClassDirectory(options);
        if (!Directory.Exists(root))
        {
            return [];
        }

        // cardN is the GPU; cardN-<connector> entries are its outputs and renderDN the render node.
        return Directory.GetDirectories(root)
            .Where(static d => IsCard(SysfsLinks.LastSegment(d)))
            .Order(StringComparer.Ordinal);
    }

    private static bool IsCard(ReadOnlySpan<char> name) => name.Length > 4 &&
        name.StartsWith("card", StringComparison.Ordinal) && !name[4..].ContainsAnyExceptInRange('0', '9');

    private void Release()
    {
        foreach (var gpu in _gpus)
        {
            gpu.Dispose();
        }

        _gpus = [];
    }

    private enum ValueFormat : byte
    {
        Integer,
        DpmClock,
    }

    private readonly record struct DrmAttribute(string FileName, string Key, string Name, SensorKind Kind,
        SensorRole Role, ValueFormat Format);

    private static readonly DrmAttribute[] Attributes =
    [
        new("gpu_busy_percent", "utilization", "Load", SensorKind.Utilization, SensorRole.GpuUtilization,
            ValueFormat.Integer),
        new("mem_info_vram_used", "memory/used", "Memory used", SensorKind.Data, SensorRole.GpuMemoryUsed,
            ValueFormat.Integer),
        new("mem_info_vram_total", "memory/total", "Memory total", SensorKind.Data, SensorRole.GpuMemoryTotal,
            ValueFormat.Integer),
        new("mem_busy_percent", "memory/utilization", "Memory controller load", SensorKind.Utilization,
            SensorRole.None, ValueFormat.Integer),
        new("pp_dpm_sclk", "clock/core", "Core clock", SensorKind.Clock, SensorRole.GpuCoreClock,
            ValueFormat.DpmClock),
        new("pp_dpm_mclk", "clock/memory", "Memory clock", SensorKind.Clock, SensorRole.None, ValueFormat.DpmClock),
    ];

    private sealed class Gpu : IDisposable
    {
        private Gpu(SysFile?[] files, RuntimeSuspendProbe? suspend)
        {
            Files = files;
            Suspend = suspend;
        }

        public SysFile?[] Files { get; }
        public SensorHandle[] Handles { get; } = new SensorHandle[Attributes.Length];
        public RuntimeSuspendProbe? Suspend { get; }

        /// <summary>
        /// Opens the attributes that read and parse now, or returns null when there are none. A suspended GPU is
        /// not read (that could wake it): its existing attributes are trusted until it is sampled awake.
        /// </summary>
        /// <param name="device">The card's <c>device</c> directory.</param>
        /// <param name="unreadable">Receives the attributes that exist but did not read and parse.</param>
        public static Gpu? Open(string device, List<string> unreadable)
        {
            var suspend = RuntimeSuspendProbe.TryOpen(device);
            var suspended = suspend?.IsSuspended() == true;
            var files = new SysFile?[Attributes.Length];
            var any = false;
            for (var i = 0; i < Attributes.Length; i++)
            {
                var file = SysFile.TryOpen(Path.Join(device, Attributes[i].FileName), 256);
                if (file is null)
                {
                    continue;
                }

                if (suspended || (file.TryRead(out var content) && TryParse(Attributes[i].Format, content, out _)))
                {
                    files[i] = file;
                    any = true;
                }
                else
                {
                    // Failing with EOPNOTSUPP/EINVAL (APUs without dedicated VRAM, fixed clocks).
                    unreadable.Add(Attributes[i].FileName);
                    file.Dispose();
                }
            }

            if (any)
            {
                return new Gpu(files, suspend);
            }

            suspend?.Dispose();
            return null;
        }

        public void Dispose()
        {
            foreach (var file in Files)
            {
                file?.Dispose();
            }

            Suspend?.Dispose();
        }
    }
}
