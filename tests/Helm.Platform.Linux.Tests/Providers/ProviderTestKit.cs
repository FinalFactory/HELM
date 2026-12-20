using Helm.Core.Platform;
using Helm.Core.Sensors;
using Helm.Platform.Linux.Providers;

namespace Helm.Platform.Linux.Tests.Providers;

/// <summary>A clock the test moves by hand, so rates are exact.</summary>
internal sealed class ManualTimeProvider : TimeProvider
{
    private long _timestamp = TimeSpan.TicksPerDay;

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override long GetTimestamp() => _timestamp;

    public void Advance(TimeSpan elapsed) => _timestamp += elapsed.Ticks;
}

/// <summary>Drives providers through the real sampler and snapshot store, as the app does.</summary>
internal sealed class ProviderRun : IDisposable
{
    private readonly SensorSnapshotStore _store = new();

    public ProviderRun(ISensorProvider provider, TimeProvider? time = null)
        : this([provider], time)
    {
    }

    public ProviderRun(ISensorProvider[] providers, TimeProvider? time = null)
    {
        var clock = time ?? new ManualTimeProvider();
        Time = clock as ManualTimeProvider;
        Sampler = new SensorSampler(providers, timeProvider: clock);
        Sampler.AddSink(_store);
    }

    /// <summary>Both hwmon instances (general chips and disk chips), as the backend registers them.</summary>
    public static ProviderRun Hwmon(LinuxPlatformOptions options, DeviceLinkResolver? resolve = null) =>
        new([
            new HwmonProvider(options, resolve, HwmonChipSet.General),
            new HwmonProvider(options, resolve, HwmonChipSet.Storage),
        ]);

    public SensorSampler Sampler { get; }

    public ManualTimeProvider? Time { get; }

    public SensorCatalog Catalog => Sampler.Catalog;

    /// <summary>Advances the clock and samples once.</summary>
    public SensorSnapshot Sample(TimeSpan after)
    {
        Time!.Advance(after);
        return Sample();
    }

    public IReadOnlyList<string> Diagnostics(string provider) =>
        Sampler.GetProviderStatuses().Single(s => s.Name == provider).Diagnostics;

    /// <summary>Samples once and returns the snapshot.</summary>
    public SensorSnapshot Sample()
    {
        Sampler.SampleOnce();
        return _store.Capture();
    }

    public double Value(string id) => _store.Get(new SensorId(id)).Raw;

    public SensorDescriptor Sensor(string id) =>
        Catalog.TryGetSensor(new SensorId(id), out var sensor)
            ? sensor
            : throw new Xunit.Sdk.XunitException(
                $"Sensor '{id}' is missing. Declared: {string.Join(", ", Catalog.Sensors.Select(s => s.Id.Value))}. " +
                Status());

    public HardwareComponent Component(string id) =>
        Catalog.TryGetComponent(new ComponentId(id), out var component)
            ? component
            : throw new Xunit.Sdk.XunitException(
                $"Component '{id}' is missing. " +
                $"Declared: {string.Join(", ", Catalog.Components.Select(c => c.Id.Value))}. " +
                Status());

    public string Status() =>
        string.Join("; ", Sampler.GetProviderStatuses().Select(s => $"{s.Name}: {s.State} {s.LastError}"));

    public void Dispose() => Sampler.Dispose();
}

/// <summary>A writable copy of a fixture tree, or an empty tree, in a temporary directory.</summary>
internal sealed class TempTree : IDisposable
{
    public TempTree(string? fixture = null)
    {
        Root = Path.Combine(Path.GetTempPath(), "helm-providers-" + Guid.NewGuid().ToString("N"));
        System.IO.Directory.CreateDirectory(Root);
        if (fixture is not null)
        {
            Copy(Fixtures.Path(fixture), Root);
        }
    }

    public string Root { get; }

    public LinuxPlatformOptions Options => new()
    {
        ProcRoot = Path.Combine(Root, "proc"),
        SysRoot = Path.Combine(Root, "sys"),
        EtcRoot = Path.Combine(Root, "etc"),
        UsrLibRoot = Path.Combine(Root, "usr", "lib"),
    };

    public string Write(string relativePath, string content)
    {
        var path = Path.Combine(Root, relativePath);
        System.IO.Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return path;
    }

    public string Directory(string relativePath) =>
        System.IO.Directory.CreateDirectory(Path.Combine(Root, relativePath)).FullName;

    /// <summary>Creates a relative symlink, as sysfs has them. Linux only.</summary>
    public void Link(string relativePath, string target)
    {
        var path = Path.Combine(Root, relativePath);
        System.IO.Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        System.IO.Directory.CreateSymbolicLink(path, target);
    }

    public void Dispose()
    {
        try
        {
            System.IO.Directory.Delete(Root, recursive: true);
        }
        catch (IOException)
        {
            // Best effort: a leaked temp directory must not fail the test.
        }
    }

    private static void Copy(string source, string destination)
    {
        foreach (var directory in System.IO.Directory.GetDirectories(source, "*", SearchOption.AllDirectories))
        {
            System.IO.Directory.CreateDirectory(Path.Combine(destination, Path.GetRelativePath(source, directory)));
        }

        foreach (var file in System.IO.Directory.GetFiles(source, "*", SearchOption.AllDirectories))
        {
            File.Copy(file, Path.Combine(destination, Path.GetRelativePath(source, file)));
        }
    }
}

internal static class Fixtures
{
    public static string Path(string name) =>
        System.IO.Path.Combine(AppContext.BaseDirectory, "Fixtures", "providers", name);

    public static LinuxPlatformOptions Options(string name) => new()
    {
        ProcRoot = System.IO.Path.Combine(Path(name), "proc"),
        SysRoot = System.IO.Path.Combine(Path(name), "sys"),
        EtcRoot = System.IO.Path.Combine(Path(name), "etc"),
        UsrLibRoot = System.IO.Path.Combine(Path(name), "usr", "lib"),
    };

    /// <summary>
    /// Stands in for symlink resolution on fixture trees (which cannot hold symlinks on Windows): maps the part of
    /// a link path below <c>class/</c> (for example <c>hwmon/hwmon5/device</c>) to the device path sysfs would give.
    /// </summary>
    public static DeviceLinkResolver Resolver(IReadOnlyDictionary<string, string> links) => linkPath =>
    {
        var normalized = linkPath.Replace('\\', '/');
        var at = normalized.LastIndexOf("/class/", StringComparison.Ordinal);
        return at >= 0 && links.TryGetValue(normalized[(at + "/class/".Length)..], out var target) ? target : null;
    };

    /// <summary>Device links of the desktop fixture, as on a Ryzen + Radeon machine.</summary>
    public static IReadOnlyDictionary<string, string> DesktopLinks { get; } = new Dictionary<string, string>
    {
        ["hwmon/hwmon1/device"] = "/sys/devices/pci0000:00/0000:00:01.2/0000:04:00.0/nvme/nvme0",
        ["hwmon/hwmon2/device"] = "/sys/devices/pci0000:00/0000:00:18.3",
        ["hwmon/hwmon3/device"] = "/sys/devices/platform/nct6775.656",
        ["hwmon/hwmon4/device"] = "/sys/devices/pci0000:00/0000:00:17.0/ata1/host0/target0:0:0/0:0:0:0",
        ["hwmon/hwmon5/device"] = "/sys/devices/pci0000:00/0000:00:01.1/0000:01:00.0/0000:02:00.0/0000:03:00.0",
        ["hwmon/hwmon6/device"] = "/sys/devices/pci0000:00/0000:00:14.0/i2c-1/1-0051",
        ["hwmon/hwmon7/device"] = "/sys/devices/pci0000:00/0000:00:14.0/i2c-1/1-0053",
        ["hwmon/hwmon8/device"] = "/sys/devices/platform/it87.2608",
        ["drm/card1/device"] = "/sys/devices/pci0000:00/0000:00:01.1/0000:01:00.0/0000:02:00.0/0000:03:00.0",
        ["drm/card1/device/driver"] = "/sys/bus/pci/drivers/amdgpu",
    };

    public static IReadOnlyDictionary<string, string> LaptopLinks { get; } = new Dictionary<string, string>
    {
        ["hwmon/hwmon4/device"] = "/sys/devices/platform/coretemp.0",
        ["hwmon/hwmon6/device"] = "/sys/devices/platform/thinkpad_hwmon",
    };
}

/// <summary>A backend that registers only the Linux providers, to test their registration in isolation.</summary>
internal sealed class ProvidersOnlyBackend(LinuxPlatformOptions options) : IPlatformBackend
{
    public string Name => "linux-providers-test";

    public void Configure(PlatformBuilder builder) => LinuxProviders.Register(builder, options);
}
