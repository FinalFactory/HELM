using System.Runtime.Versioning;
using Helm.Core.Platform;
using Helm.Core.Sensors;

namespace Helm.Sensors.Nvml.Tests;

/// <summary>Provider behavior against <see cref="FakeNvml"/>. Methods of one class run sequentially in xUnit.</summary>
[SupportedOSPlatform("windows")]
[SupportedOSPlatform("linux")]
public sealed class NvmlFakeTests
{
    private const string Gpu = "gpu/pci-0000:01:00.0";

    private readonly PowerSwitch _power = new();

    public NvmlFakeTests() => FakeNvml.Reset();

    [NvidiaFact]
    public void Discovers_the_gpu_by_pci_address_with_properties()
    {
        using var sampler = CreateSampler(out _);
        sampler.SampleOnce();

        Assert.True(sampler.Catalog.TryGetComponent(new ComponentId(Gpu), out var gpu));
        Assert.Equal(ComponentKind.Gpu, gpu.Kind);
        Assert.Equal("Fake GeForce", gpu.Name);
        Assert.Equal(ComponentIds.System, gpu.Parent);
        Assert.Equal("GPU-11111111-2222-3333-4444-555555555555", gpu.GetProperty(ComponentProperties.Uuid));
        Assert.Equal("591.86", gpu.GetProperty(ComponentProperties.Driver));
        Assert.Equal("NVIDIA", gpu.GetProperty(ComponentProperties.Vendor));
        Assert.Equal("Fake GeForce", gpu.GetProperty(ComponentProperties.Model));
        Assert.True(gpu.TryGetDouble(ComponentProperties.PowerLimitWatts, out var limit));
        Assert.Equal(450, limit);
        Assert.Equal("10de", gpu.GetProperty(ComponentProperties.PciVendorId));
        Assert.Equal("2684", gpu.GetProperty(ComponentProperties.PciDeviceId));
        Assert.True(gpu.TryGetPciAddress(out var address));
        Assert.Equal(new PciAddress(0, 1, 0, 0), address);
        Assert.False(gpu.Properties.ContainsKey("power-limit"));
    }

    [NvidiaFact]
    public void Writes_every_sensor_in_canonical_units()
    {
        using var sampler = CreateSampler(out var store);
        using var energy = sampler.Request(new SensorId(Gpu + "/energy"));
        sampler.SampleOnce();

        Assert.Equal(37, Value(store, "utilization"));
        Assert.Equal(12, Value(store, "memory/utilization"));
        Assert.Equal(1UL << 30, Value(store, "memory/used"));
        Assert.Equal(256UL << 20, Value(store, "memory/reserved"));
        Assert.Equal(24UL << 30, Value(store, "memory/total"));
        Assert.Equal(45, Value(store, "temperature"));
        Assert.Equal(123.456, Value(store, "power"), 9);
        Assert.Equal(5000.25, Value(store, "energy"), 9);
        Assert.Equal(2_520_000_000, Value(store, "clock/core"));
        Assert.Equal(2_535_000_000, Value(store, "clock/sm"));
        Assert.Equal(10_501_000_000, Value(store, "clock/memory"));
        Assert.Equal(30, Value(store, "fan"));
        Assert.Equal(5, Value(store, "encoder"));
        Assert.Equal(7, Value(store, "decoder"));

        var catalog = sampler.Catalog;
        Assert.Equal(SensorRole.GpuUtilization, Sensor(catalog, "utilization").Role);
        Assert.Equal(SensorRole.GpuMemoryUsed, Sensor(catalog, "memory/used").Role);
        Assert.Equal(SensorRole.GpuMemoryTotal, Sensor(catalog, "memory/total").Role);
        Assert.Equal(SensorRole.GpuTemperature, Sensor(catalog, "temperature").Role);
        Assert.Equal(SensorRole.GpuPower, Sensor(catalog, "power").Role);
        Assert.Equal(SensorRole.GpuCoreClock, Sensor(catalog, "clock/core").Role);
        Assert.Equal(SensorRole.None, Sensor(catalog, "memory/reserved").Role);
        Assert.Equal(SensorKind.Data, Sensor(catalog, "memory/reserved").Kind);

        // NVML only knows the fan's intended duty (may exceed 100 %, ignores a blocked fan): a duty role, not a speed.
        Assert.Equal(SensorRole.GpuFanControl, Sensor(catalog, "fan").Role);
        Assert.Equal(SensorKind.FanControl, Sensor(catalog, "fan").Kind);
        Assert.Contains("target", Sensor(catalog, "fan").Name, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(SensorKind.Energy, Sensor(catalog, "energy").Kind);
        Assert.Equal(SensorCost.High, Sensor(catalog, "energy").Cost);
        Assert.Equal("nvml.slow", Sensor(catalog, "fan").Provider);
        Assert.Equal("nvml", Sensor(catalog, "utilization").Provider);
    }

    [NvidiaFact]
    public void Energy_is_read_only_while_requested()
    {
        using var sampler = CreateSampler(out var store, NvmlSensorSet.Slow);
        sampler.SampleOnce();

        Assert.True(double.IsNaN(Value(store, "energy")));
        Assert.Equal(30, Value(store, "fan"));
    }

    [NvidiaFact]
    public void Not_supported_sensors_are_not_declared()
    {
        FakeNvml.FanResult = NvmlReturn.NotSupported;
        using var sampler = CreateSampler(out _);
        sampler.SampleOnce();

        Assert.False(sampler.Catalog.TryGetSensor(new SensorId(Gpu + "/fan"), out _));
        Assert.True(sampler.Catalog.TryGetSensor(new SensorId(Gpu + "/energy"), out _));
        Assert.True(sampler.Catalog.TryGetSensor(new SensorId(Gpu + "/temperature"), out _));
    }

    [NvidiaFact]
    public void Missing_optional_exports_are_not_offered()
    {
        FakeNvml.MissingExports.UnionWith(["nvmlDeviceGetEncoderUtilization", "nvmlDeviceGetTotalEnergyConsumption"]);
        using var sampler = CreateSampler(out _);
        sampler.SampleOnce();

        Assert.False(sampler.Catalog.TryGetSensor(new SensorId(Gpu + "/encoder"), out _));
        Assert.False(sampler.Catalog.TryGetSensor(new SensorId(Gpu + "/energy"), out _));
        Assert.True(sampler.Catalog.TryGetSensor(new SensorId(Gpu + "/decoder"), out _));
    }

    [NvidiaFact]
    public void Memory_falls_back_to_v1_without_a_reserved_sensor()
    {
        FakeNvml.MissingExports.Add("nvmlDeviceGetMemoryInfo_v2");
        using var sampler = CreateSampler(out var store, NvmlSensorSet.Fast);
        sampler.SampleOnce();

        Assert.Equal((1UL << 30) + (256UL << 20), Value(store, "memory/used"));
        Assert.Equal(24UL << 30, Value(store, "memory/total"));
        Assert.False(sampler.Catalog.TryGetSensor(new SensorId(Gpu + "/memory/reserved"), out _));
    }

    [NvidiaFact]
    public void Memory_falls_back_to_v1_when_v2_is_not_supported()
    {
        FakeNvml.MemoryV2Result = NvmlReturn.NotSupported;
        using var sampler = CreateSampler(out var store, NvmlSensorSet.Fast);
        sampler.SampleOnce();

        Assert.Equal((1UL << 30) + (256UL << 20), Value(store, "memory/used"));
        Assert.False(sampler.Catalog.TryGetSensor(new SensorId(Gpu + "/memory/reserved"), out _));
    }

    [NvidiaFact]
    public void Missing_required_export_fails_to_bind()
    {
        FakeNvml.MissingExports.Add("nvmlDeviceGetCount_v2");
        Assert.Throws<InvalidOperationException>(FakeNvml.Bind);
    }

    [NvidiaFact]
    public void Falls_back_to_the_legacy_temperature_call()
    {
        FakeNvml.TemperatureVResult = NvmlReturn.NotSupported;
        using var sampler = CreateSampler(out var store, NvmlSensorSet.Fast);
        sampler.SampleOnce();
        var versionedCalls = FakeNvml.TemperatureVCalls;
        sampler.SampleOnce();

        Assert.Equal(46, Value(store, "temperature"));
        Assert.Equal(versionedCalls, FakeNvml.TemperatureVCalls); // probed once, never sampled
    }

    [NvidiaFact]
    public void Temporarily_unreadable_sensor_stays_unavailable_without_failing()
    {
        using var sampler = CreateSampler(out var store, NvmlSensorSet.Fast);
        sampler.SampleOnce();
        FakeNvml.TemperatureVResult = NvmlReturn.Unknown;
        sampler.SampleOnce();

        Assert.True(double.IsNaN(Value(store, "temperature")));
        Assert.Equal(37, Value(store, "utilization"));
        Assert.Equal(ProviderState.Active, sampler.GetProviderStatuses()[0].State);
    }

    [NvidiaFact]
    public void All_reads_failing_reports_failed()
    {
        using var sampler = CreateSampler(out var store, NvmlSensorSet.Fast);
        sampler.SampleOnce();
        FakeNvml.ReadResult = NvmlReturn.Unknown;
        sampler.SampleOnce();

        var status = sampler.GetProviderStatuses()[0];
        Assert.Equal(ProviderState.Failing, status.State);
        Assert.Equal(1, status.ConsecutiveFailures);
        Assert.True(double.IsNaN(Value(store, "utilization")));
    }

    [NvidiaFact]
    public void Lost_gpu_triggers_rediscovery_without_its_sensors()
    {
        using var sampler = CreateSampler(out _, NvmlSensorSet.Fast);
        sampler.SampleOnce();
        var version = sampler.Catalog.Version;

        FakeNvml.ReadResult = NvmlReturn.GpuIsLost;
        sampler.SampleOnce();

        Assert.Equal(version + 1, sampler.Catalog.Version);
        Assert.Empty(sampler.Catalog.GetSensors(new ComponentId(Gpu)));

        // Rediscovered without sensors, the lost GPU no longer forces a rediscovery every tick.
        sampler.SampleOnce();
        Assert.Equal(version + 1, sampler.Catalog.Version);
        Assert.Equal(ProviderState.Active, sampler.GetProviderStatuses()[0].State);
    }

    [NvidiaFact]
    public void Device_count_change_triggers_rediscovery()
    {
        using var sampler = CreateSampler(out var store, NvmlSensorSet.Fast);
        sampler.SampleOnce();
        var version = sampler.Catalog.Version;

        FakeNvml.DeviceCount = 2;
        sampler.SampleOnce();
        sampler.SampleOnce();

        Assert.Equal(version + 1, sampler.Catalog.Version);
        Assert.True(sampler.Catalog.TryGetComponent(new ComponentId("gpu/pci-0000:02:00.0"), out _));
        Assert.Equal(37, store.Get(new SensorId("gpu/pci-0000:02:00.0/utilization")).Raw);
    }

    [NvidiaFact]
    public void Device_count_is_checked_only_at_the_topology_interval()
    {
        using var sampler = CreateSampler(out _, NvmlSensorSet.Fast, TimeSpan.FromHours(1));
        sampler.SampleOnce();
        var version = sampler.Catalog.Version;
        var countCalls = FakeNvml.CountCalls;

        FakeNvml.DeviceCount = 2;
        for (var i = 0; i < 5; i++)
        {
            sampler.SampleOnce();
        }

        Assert.Equal(countCalls, FakeNvml.CountCalls);
        Assert.Equal(version, sampler.Catalog.Version);
    }

    [NvidiaFact]
    public void Gpu_set_change_is_reported_before_any_read()
    {
        using var sampler = CreateSampler(out _, NvmlSensorSet.Fast);
        sampler.SampleOnce();

        // The provider must return TopologyChanged before reading; the sampler then rediscovers (one probe per sensor
        // group) and samples again. So the tick costs exactly one discovery plus one sample of the new set.
        var expected = CountReadsOfOneDiscoveryAndSample(2);
        FakeNvml.ReadCalls = 0;
        FakeNvml.DeviceCount = 2;
        sampler.SampleOnce();

        Assert.Equal(expected, FakeNvml.ReadCalls);
    }

    [NvidiaFact]
    public void Gpu_that_appears_later_is_added_in_the_same_tick()
    {
        FakeNvml.DeviceCount = 0;
        using var sampler = CreateSampler(out var store, NvmlSensorSet.Fast);
        sampler.SampleOnce();

        var status = sampler.GetProviderStatuses()[0];
        Assert.Equal(0, status.SensorCount);
        Assert.Contains(status.Diagnostics, d => d.Contains("no GPU", StringComparison.Ordinal));

        FakeNvml.DeviceCount = 1;
        sampler.SampleOnce();

        Assert.True(sampler.Catalog.TryGetComponent(new ComponentId(Gpu), out _));
        Assert.Equal(37, Value(store, "utilization"));
        Assert.Empty(sampler.GetProviderStatuses()[0].Diagnostics);
    }

    [NvidiaFact]
    public void Gpu_that_cannot_be_opened_is_reported_as_diagnostic()
    {
        FakeNvml.HandleResult = NvmlReturn.NoPermission;
        using var sampler = CreateSampler(out _, NvmlSensorSet.Fast);
        sampler.SampleOnce();

        var status = sampler.GetProviderStatuses()[0];
        Assert.Equal(0, status.SensorCount);
        Assert.Contains(status.Diagnostics, d => d.Contains("GPU 0 cannot be opened", StringComparison.Ordinal));
    }

    [NvidiaFact]
    public void Suspended_gpu_is_not_queried_and_reads_unavailable()
    {
        using var sampler = CreateSampler(out var store);
        sampler.SampleOnce();
        Assert.Equal(37, Value(store, "utilization"));
        var version = sampler.Catalog.Version;

        _power.Suspended = true;
        FakeNvml.ReadCalls = 0;
        for (var i = 0; i < 3; i++)
        {
            sampler.SampleOnce();
        }

        Assert.Equal(0, FakeNvml.ReadCalls);
        Assert.True(double.IsNaN(Value(store, "utilization")));
        Assert.True(double.IsNaN(Value(store, "temperature")));
        Assert.Equal(version, sampler.Catalog.Version);
        Assert.All(sampler.GetProviderStatuses(), s => Assert.NotEqual(ProviderState.Failing, s.State));

        _power.Suspended = false;
        sampler.SampleOnce();
        Assert.Equal(37, Value(store, "utilization"));
    }

    [NvidiaFact]
    public void Gpu_suspended_at_discovery_gets_its_sensors_when_it_wakes()
    {
        _power.Suspended = true;
        using var sampler = CreateSampler(out var store, NvmlSensorSet.Fast);
        sampler.SampleOnce();
        sampler.SampleOnce();

        Assert.Equal(0, FakeNvml.ReadCalls); // not even probed
        Assert.True(sampler.Catalog.TryGetComponent(new ComponentId(Gpu), out var gpu));
        Assert.Equal(ComponentKind.Gpu, gpu.Kind);
        Assert.Empty(sampler.Catalog.GetSensors(new ComponentId(Gpu)));
        Assert.Contains(sampler.GetProviderStatuses()[0].Diagnostics,
            d => d.Contains("runtime-suspended", StringComparison.Ordinal));

        _power.Suspended = false;
        sampler.SampleOnce();

        Assert.Equal(37, Value(store, "utilization"));
        Assert.True(sampler.Catalog.TryGetComponent(new ComponentId(Gpu), out gpu));
        Assert.Equal("Fake GeForce", gpu.Name);
        Assert.Empty(sampler.GetProviderStatuses()[0].Diagnostics);
    }

    [NvidiaFact]
    public void Power_state_probes_are_disposed_with_rediscovery_and_the_provider()
    {
        var opened = new List<FakePowerState>();
        var options = new NvmlProviderOptions(TimeSpan.Zero, _ =>
        {
            var state = new FakePowerState();
            opened.Add(state);
            return state;
        });
        var provider = NvmlSensorProvider.TryCreate(FakeNvml.Bind(), NvmlSensorSet.Fast, out _, options);
        Assert.NotNull(provider);
        using (var sampler = new SensorSampler([provider]))
        {
            sampler.SampleOnce();
            FakeNvml.DeviceCount = 2;
            sampler.SampleOnce();
        }

        Assert.Equal(3, opened.Count); // 1 GPU, then 2 after the rediscovery
        Assert.All(opened, s => Assert.True(s.Disposed));
    }

    [Theory]
    [InlineData("suspended\n", true)]
    [InlineData("suspending\n", true)]
    [InlineData("active\n", false)]
    [InlineData("resuming\n", false)]
    [InlineData("unsupported\n", false)]
    [InlineData("error\n", false)]
    [InlineData("", false)]
    public void Runtime_status_text_is_parsed(string content, bool suspended) =>
        Assert.Equal(suspended, RuntimeStatusText.IsSuspended(System.Text.Encoding.ASCII.GetBytes(content)));

    [Fact]
    public void Sysfs_runtime_status_rereads_a_real_attribute()
    {
        if (!OperatingSystem.IsLinux())
        {
            return; // sysfs exists on Linux only.
        }

        foreach (var directory in Directory.EnumerateDirectories("/sys/bus/pci/devices"))
        {
            var path = Path.Join(directory, "power", "runtime_status");
            if (!File.Exists(path) || !PciAddress.TryParse(Path.GetFileName(directory), out var address))
            {
                continue;
            }

            using var status = SysfsRuntimeStatus.TryOpen(address);
            Assert.NotNull(status);
            // File.ReadAllBytes trusts the 4096-byte size sysfs reports and fails on the short read.
            var expected = RuntimeStatusText.IsSuspended(System.Text.Encoding.ASCII.GetBytes(File.ReadAllText(path)));
            Assert.Equal(expected, status.IsSuspended());
            Assert.Equal(expected, status.IsSuspended()); // read again from offset 0
            return;
        }
    }

    [NvidiaFact]
    public void Init_failure_returns_null_with_nvml_error_text()
    {
        FakeNvml.InitResult = NvmlReturn.DriverNotLoaded;
        var provider = NvmlSensorProvider.TryCreate(FakeNvml.Bind(), NvmlSensorSet.Fast, out var error);

        Assert.Null(provider);
        Assert.Equal("Driver Not Loaded (9)", error);
    }

    [NvidiaFact]
    public void Extension_reports_init_failure_once_as_diagnostic()
    {
        FakeNvml.InitResult = NvmlReturn.DriverNotLoaded;
        var api = FakeNvml.Bind();
        using var services = PlatformBuilder.Build(new TestBackend(b => NvmlExtension.Configure(b, () => (api, null))));

        Assert.Empty(services.CreateSensorProviders());
        var diagnostic = Assert.Single(services.Diagnostics);
        Assert.Contains("NVML could not initialize", diagnostic, StringComparison.Ordinal);
        Assert.Contains("Driver Not Loaded", diagnostic, StringComparison.Ordinal);
    }

    [NvidiaFact]
    public void Extension_registers_fast_and_slow_providers_when_nvml_initializes()
    {
        var api = FakeNvml.Bind();
        using var services = PlatformBuilder.Build(new TestBackend(b => NvmlExtension.Configure(b, () => (api, null))));

        var providers = services.CreateSensorProviders();
        Assert.Equal(["nvml", "nvml.slow"], providers.Select(p => p.Name));
        Assert.Equal(TimeSpan.Zero, providers[0].MinimumInterval);
        Assert.Equal(NvmlSensorProvider.SlowInterval, providers[1].MinimumInterval);
        Assert.Equal(2, FakeNvml.InitCalls);
        foreach (var provider in providers)
        {
            provider.Dispose();
        }

        Assert.Equal(2, FakeNvml.ShutdownCalls);
        Assert.Empty(services.Diagnostics);
    }

    [NvidiaFact]
    public void Dispose_shuts_nvml_down_exactly_once()
    {
        var provider = NvmlSensorProvider.TryCreate(FakeNvml.Bind(), NvmlSensorSet.Fast, out _);
        Assert.NotNull(provider);

        provider.Dispose();
        provider.Dispose();

        Assert.Equal(1, FakeNvml.InitCalls);
        Assert.Equal(1, FakeNvml.ShutdownCalls);
    }

    [NvidiaFact]
    public void Warm_sampling_allocates_nothing()
    {
        using var sampler = CreateSampler(out _);
        using var energy = sampler.Request(new SensorId(Gpu + "/energy"));
        for (var i = 0; i < 5; i++)
        {
            sampler.SampleOnce();
        }

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 1000; i++)
        {
            sampler.SampleOnce();
        }

        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    /// <summary>
    /// Samples both sensor sets, or only <paramref name="set"/>. The GPU set is checked every tick unless
    /// <paramref name="topologyInterval"/> says otherwise; every GPU follows <see cref="_power"/>.
    /// </summary>
    private SensorSampler CreateSampler(out SensorSnapshotStore store, NvmlSensorSet? set = null,
        TimeSpan? topologyInterval = null)
    {
        var api = FakeNvml.Bind();
        var options = new NvmlProviderOptions(topologyInterval ?? TimeSpan.Zero, _ => _power.Open());
        NvmlSensorSet[] sets = set is { } only ? [only] : [NvmlSensorSet.Fast, NvmlSensorSet.Slow];
        var providers = sets.Select(s => NvmlSensorProvider.TryCreate(api, s, out _, options) ??
            throw new InvalidOperationException("Fake NVML did not initialize.")).ToArray();
        var sampler = new SensorSampler(providers);
        store = new SensorSnapshotStore();
        sampler.AddSink(store);
        return sampler;
    }

    /// <summary>Per-device reads of one Fast discovery (probes) plus one sample of <paramref name="gpus"/>.</summary>
    private static int CountReadsOfOneDiscoveryAndSample(uint gpus)
    {
        var count = FakeNvml.DeviceCount;
        FakeNvml.DeviceCount = gpus;
        try
        {
            var provider = NvmlSensorProvider.TryCreate(FakeNvml.Bind(), NvmlSensorSet.Fast, out _,
                new NvmlProviderOptions(TimeSpan.Zero, _ => null));
            using var sampler = new SensorSampler([provider!]);
            FakeNvml.ReadCalls = 0;
            sampler.SampleOnce();
            return FakeNvml.ReadCalls;
        }
        finally
        {
            FakeNvml.DeviceCount = count;
        }
    }

    private static double Value(SensorSnapshotStore store, string key) => store.Get(new SensorId(Gpu + "/" + key)).Raw;

    private static SensorDescriptor Sensor(SensorCatalog catalog, string key) =>
        catalog.TryGetSensor(new SensorId(Gpu + "/" + key), out var sensor)
            ? sensor
            : throw new InvalidOperationException("Missing sensor " + key);

    /// <summary>The power state of every fake GPU; <see cref="Open"/> hands out probes that follow it.</summary>
    private sealed class PowerSwitch
    {
        public bool Suspended { get; set; }

        public FakePowerState Open() => new(this);
    }

    private sealed class FakePowerState(PowerSwitch? owner = null) : IGpuPowerState
    {
        public bool Disposed { get; private set; }

        public bool IsSuspended() => owner?.Suspended ?? false;

        public void Dispose() => Disposed = true;
    }

    private sealed class TestBackend(Action<PlatformBuilder> configure) : IPlatformBackend
    {
        public string Name => "test";

        public void Configure(PlatformBuilder builder) => configure(builder);
    }
}
