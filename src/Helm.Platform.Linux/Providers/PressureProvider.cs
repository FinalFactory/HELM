using Helm.Core.Sensors;
using Helm.Platform.Linux.IO;

namespace Helm.Platform.Linux.Providers;

/// <summary>
/// Pressure stall information (<c>/proc/pressure/cpu|memory|io</c>): the share of wall time in which some or all
/// non-idle tasks were stalled on a resource. Computed from the cumulative <c>total=</c> microseconds over the
/// sampling interval, so the value matches the UI's tick instead of the kernel's fixed 10/60/300 s averages.
/// Readable without privileges.
/// </summary>
internal sealed class PressureProvider : ISensorProvider
{
    private const double MicrosecondsPerSecondPerPercent = 10_000;

    private readonly LinuxPlatformOptions _options;
    private Resource[] _resources = [];

    public PressureProvider(LinuxPlatformOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options;
    }

    public string Name => "linux.psi";

    public TimeSpan MinimumInterval => TimeSpan.Zero;

    public static string PressureDirectory(LinuxPlatformOptions options) => Path.Join(options.ProcRoot, "pressure");

    /// <summary>Creates the provider, or returns null when the kernel has no PSI (or it is disabled).</summary>
    public static PressureProvider? TryCreate(LinuxPlatformOptions options) =>
        IsAvailable(options) ? new PressureProvider(options) : null;

    /// <summary>
    /// True if a pressure file is readable. Kernels without CONFIG_PSI or booted with <c>psi=0</c> have no
    /// <c>/proc/pressure</c>.
    /// </summary>
    public static bool IsAvailable(LinuxPlatformOptions options)
    {
        foreach (var name in (ReadOnlySpan<string>)["cpu", "memory", "io"])
        {
            using var file = SysFile.TryOpen(Path.Join(PressureDirectory(options), name), 256);
            if (file is not null && file.TryRead(out var content) && TryParse(content, out _, out _))
            {
                return true;
            }
        }

        return false;
    }

    public void Discover(ISensorRegistrar registrar)
    {
        ArgumentNullException.ThrowIfNull(registrar);
        Release();
        var resources = new List<Resource>();
        try
        {
            // System-wide "full" CPU pressure is undefined (the kernel reports it only for cgroups), so cpu
            // exposes "some" only.
            Add(registrar, resources, "cpu", ComponentIds.Cpu, withFull: false);
            Add(registrar, resources, "memory", ComponentIds.Memory, withFull: true);
            Add(registrar, resources, "io", ComponentIds.Storage, withFull: true);
        }
        catch
        {
            foreach (var resource in resources)
            {
                resource.File.Dispose();
            }

            throw;
        }

        _resources = [.. resources];
    }

    public SampleStatus Sample(SensorWriter writer, in SampleContext context)
    {
        var any = false;
        foreach (var resource in _resources)
        {
            if (!resource.File.TryRead(out var content) || !TryParse(content, out var some, out var full))
            {
                continue;
            }

            any = true;
            Write(writer, resource.Some, ref resource.SomeRate, some, context);
            if (resource.Full.IsValid && full is { } fullTotal)
            {
                Write(writer, resource.Full, ref resource.FullRate, fullTotal, context);
            }
        }

        return any || _resources.Length == 0 ? SampleStatus.Ok : SampleStatus.Failed;
    }

    public void Dispose() => Release();

    /// <summary>
    /// Reads the cumulative stall microseconds from a pressure file:
    /// <c>some avg10=0.00 avg60=0.00 avg300=0.00 total=1836225</c> and an optional <c>full …</c> line.
    /// </summary>
    internal static bool TryParse(ReadOnlySpan<byte> content, out ulong some, out ulong? full)
    {
        some = 0;
        full = null;
        var hasSome = false;
        var lines = new LineReader(content);
        while (lines.TryReadLine(out var line))
        {
            var tokens = new TokenReader(line);
            if (!tokens.TryNext(out var kind))
            {
                continue;
            }

            var isSome = kind.SequenceEqual("some"u8);
            if (!isSome && !kind.SequenceEqual("full"u8))
            {
                continue;
            }

            while (tokens.TryNext(out var token))
            {
                if (token.StartsWith("total="u8) && Ascii.TryParseUInt64(token["total="u8.Length..], out var total))
                {
                    if (isSome)
                    {
                        some = total;
                        hasSome = true;
                    }
                    else
                    {
                        full = total;
                    }

                    break;
                }
            }
        }

        return hasSome;
    }

    private static void Write(SensorWriter writer, SensorHandle handle, ref CounterRate rate, ulong total,
        in SampleContext context)
    {
        // Stalled microseconds per second of wall time; 1 000 000 µs/s is 100 %.
        var percent = rate.Update(total, context) / MicrosecondsPerSecondPerPercent;
        if (double.IsFinite(percent))
        {
            // Tick jitter can push a fully stalled interval a hair over 100 %.
            writer.Set(handle, Math.Clamp(percent, 0, 100));
        }
    }

    private void Add(ISensorRegistrar registrar, List<Resource> resources, string name, ComponentId component,
        bool withFull)
    {
        var path = Path.Join(PressureDirectory(_options), name);
        var file = SysFile.TryOpen(path, 256);
        if (file is null)
        {
            registrar.AddDiagnostic($"PSI: {path} cannot be opened; {name} pressure is not available.");
            return;
        }

        if (!file.TryRead(out var content) || !TryParse(content, out _, out var full))
        {
            // PSI compiled in but disabled for this resource (EOPNOTSUPP), or a format this parser does not know.
            file.Dispose();
            registrar.AddDiagnostic($"PSI: {path} cannot be read or parsed; {name} pressure is not available.");
            return;
        }

        var resource = new Resource(file);
        resources.Add(resource);
        DeclareComponent(registrar, component);
        resource.Some = registrar.AddSensor(new SensorInfo(component, "pressure/some", "Pressure (some)",
            SensorKind.Pressure));
        if (withFull && full is not null)
        {
            resource.Full = registrar.AddSensor(new SensorInfo(component, "pressure/full", "Pressure (full)",
                SensorKind.Pressure));
        }
    }

    private static void DeclareComponent(ISensorRegistrar registrar, ComponentId component)
    {
        if (component == ComponentIds.Cpu)
        {
            SharedComponents.DeclareCpu(registrar);
        }
        else if (component == ComponentIds.Memory)
        {
            SharedComponents.DeclareMemory(registrar);
        }
        else
        {
            SharedComponents.DeclareStorage(registrar);
        }
    }

    private void Release()
    {
        foreach (var resource in _resources)
        {
            resource.File.Dispose();
        }

        _resources = [];
    }

    private sealed class Resource(SysFile file)
    {
        public SysFile File { get; } = file;
        public SensorHandle Some;
        public SensorHandle Full;
        public CounterRate SomeRate;
        public CounterRate FullRate;
    }
}
