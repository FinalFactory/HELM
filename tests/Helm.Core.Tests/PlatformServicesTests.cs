using Helm.Core.Platform;
using Helm.Core.Sensors;
using Helm.Core.Sensors.Standard;
using Helm.Core.Tests.Fakes;

namespace Helm.Core.Tests;

public sealed class PlatformServicesTests
{
    [Fact]
    public void Features_are_looked_up_by_the_exact_registered_interface()
    {
        var source = new FakeCpuSource(2);
        using var services = PlatformBuilder.Build(new FakeBackend("test", b => b.AddFeature<ICpuSource>(source)));

        Assert.Equal("test", services.PlatformName);
        Assert.True(services.TryGet<ICpuSource>(out var found));
        Assert.Same(source, found);
        Assert.Same(source, services.Get<ICpuSource>());
        Assert.True(services.Has<ICpuSource>());
        Assert.False(services.TryGet<FakeCpuSource>(out _));
        Assert.Null(services.Get<IMemorySource>());
        Assert.False(services.Has<IMemorySource>());
    }

    [Fact]
    public void Duplicate_feature_registration_throws()
    {
        var backend = new FakeBackend("test", b =>
        {
            b.AddFeature<ICpuSource>(new FakeCpuSource(1));
            b.AddFeature<ICpuSource>(new FakeCpuSource(1));
        });

        Assert.Throws<InvalidOperationException>(() => PlatformBuilder.Build(backend));
    }

    [Fact]
    public void Builder_validates_arguments()
    {
        var backend = new FakeBackend("test", b =>
        {
            Assert.Throws<ArgumentNullException>(() => b.AddFeature<ICpuSource>(null!));
            Assert.Throws<ArgumentNullException>(() => b.AddSensorProvider(null!));
            Assert.ThrowsAny<ArgumentException>(() => b.AddDiagnostic(" "));
        });

        using var services = PlatformBuilder.Build(backend);
        Assert.Throws<ArgumentNullException>(() => PlatformBuilder.Build(null!));
    }

    [Fact]
    public void Diagnostics_are_collected_from_extensions_and_backend()
    {
        using var services = PlatformBuilder.Build(
            new FakeBackend("test", b => b.AddDiagnostic("backend: no sensors")),
            new FakeBackend("nvml", b => b.AddDiagnostic("NVML not installed")));

        Assert.Equal(["NVML not installed", "backend: no sensors"], services.Diagnostics);
    }

    [Fact]
    public void Factory_returning_null_is_skipped_and_throwing_factory_becomes_a_diagnostic()
    {
        var created = new FakeProvider("created");
        using var services = PlatformBuilder.Build(new FakeBackend("test", b => b
            .AddSensorProvider(() => null)
            .AddSensorProvider(() => throw new DllNotFoundException("libfoo missing"))
            .AddSensorProvider(() => created)));

        var providers = services.CreateSensorProviders();

        Assert.Same(created, Assert.Single(providers));
        var diagnostic = Assert.Single(services.Diagnostics);
        Assert.Equal("Additional sensors: could not start: DllNotFoundException: libfoo missing", diagnostic);
    }

    [Fact]
    public void Extension_providers_come_before_backend_providers_then_standard_providers()
    {
        var cpu = new FakeCpuSource(2);
        var memory = new FakeMemorySource(MemoryFields.Total);
        var disk = new FakeDiskSource(DiskCounterFields.Bytes);
        var network = new FakeNetworkSource(NetworkCounterFields.Bytes);
        var backend = new FakeBackend("test", b => b
            .AddFeature<INetworkSource>(network)
            .AddFeature<IDiskSource>(disk)
            .AddFeature<IMemorySource>(memory)
            .AddFeature<ICpuSource>(cpu)
            .AddSensorProvider(() => new FakeProvider("backend")));
        var extension = new FakeBackend("vendor", b => b.AddSensorProvider(() => new FakeProvider("vendor")));
        using var services = PlatformBuilder.Build(backend, extension);

        var providers = services.CreateSensorProviders();

        Assert.Equal(["vendor", "backend", "cpu", "memory", "disk", "network"], providers.Select(p => p.Name));
        Assert.IsType<CpuSensorProvider>(providers[2]);
        Assert.IsType<MemorySensorProvider>(providers[3]);
        Assert.IsType<DiskSensorProvider>(providers[4]);
        Assert.IsType<NetworkSensorProvider>(providers[5]);
    }

    [Fact]
    public void Standard_providers_are_created_only_for_registered_sources()
    {
        using var services = PlatformBuilder.Build(new FakeBackend("test",
            b => b.AddFeature<IMemorySource>(new FakeMemorySource(MemoryFields.Total))));

        var providers = services.CreateSensorProviders();

        Assert.IsType<MemorySensorProvider>(Assert.Single(providers));
    }

    [Fact]
    public void Cpu_frequency_source_adds_clock_sensors()
    {
        var cpu = new FakeCpuSource(2);
        var frequency = new FakeCpuFrequencySource(2);
        using var services = PlatformBuilder.Build(new FakeBackend("test", b => b
            .AddFeature<ICpuSource>(cpu)
            .AddFeature<ICpuFrequencySource>(frequency)));

        var harness = new ProviderHarness(Assert.Single(services.CreateSensorProviders()));

        Assert.True(harness.Has("cpu/clock"));
        Assert.True(harness.Has("cpu/0/core/1/clock"));
    }

    [Fact]
    public void Frequency_source_alone_creates_no_provider()
    {
        using var services = PlatformBuilder.Build(new FakeBackend("test",
            b => b.AddFeature<ICpuFrequencySource>(new FakeCpuFrequencySource(1))));

        Assert.Empty(services.CreateSensorProviders());
    }

    /// <summary>
    /// A source with a broken <see cref="CpuInfo"/> must not take the memory, disk and network providers down with
    /// it; factory failures are already turned into diagnostics the same way.
    /// </summary>
    [Fact]
    public void Broken_standard_source_does_not_prevent_the_other_standard_providers()
    {
        using var services = PlatformBuilder.Build(new FakeBackend("test", b => b
            .AddFeature<ICpuSource>(new FakeCpuSource(0))
            .AddFeature<IMemorySource>(new FakeMemorySource(MemoryFields.Total))));

        var providers = services.CreateSensorProviders();

        Assert.IsType<MemorySensorProvider>(Assert.Single(providers));
        Assert.Single(services.Diagnostics);
    }

    [Fact]
    public void Dispose_disposes_each_disposable_feature_exactly_once()
    {
        var shared = new DisposableSource();
        var other = new DisposableSource();
        var services = PlatformBuilder.Build(new FakeBackend("test", b => b
            .AddFeature<ICpuSource>(shared)
            .AddFeature<ICpuFrequencySource>(shared)
            .AddFeature<IMemorySource>(other)
            .AddFeature<IHostInfo>(new HostInfo())));

        services.Dispose();
        services.Dispose();

        Assert.Equal(1, shared.DisposeCount);
        Assert.Equal(1, other.DisposeCount);
        Assert.Throws<ObjectDisposedException>(() => services.CreateSensorProviders());
    }

    /// <summary>
    /// Two different feature objects that compare equal must both be released: disposal is about identity, not
    /// value equality.
    /// </summary>
    [Fact]
    public void Dispose_disposes_distinct_features_that_compare_equal()
    {
        var first = new EqualDisposable();
        var second = new EqualDisposable();
        var services = PlatformBuilder.Build(new FakeBackend("test", b => b
            .AddFeature<IHostInfo>(first)
            .AddFeature<IMemorySource>(second)));

        services.Dispose();

        Assert.Equal(1, first.DisposeCount);
        Assert.Equal(1, second.DisposeCount);
    }

    /// <summary>
    /// <see cref="SensorSampler.Dispose"/> keeps disposing after one provider throws so handles are not leaked;
    /// the services should treat their features the same way.
    /// </summary>
    [Fact]
    public void Dispose_disposes_remaining_features_when_one_throws()
    {
        var throwing = new DisposableSource { Throw = true };
        var other = new DisposableSource();
        var services = PlatformBuilder.Build(new FakeBackend("test", b => b
            .AddFeature<ICpuSource>(throwing)
            .AddFeature<IMemorySource>(other)));

        _ = Record.Exception(services.Dispose);

        Assert.Equal(1, throwing.DisposeCount);
        Assert.Equal(1, other.DisposeCount);
    }

    [Fact]
    public void Multi_features_are_listed_in_order_after_the_single_one_and_disposed_once()
    {
        var single = new DisposableSource();
        var extension = new DisposableSource();
        var backend = new DisposableSource();
        var services = PlatformBuilder.Build(
            new FakeBackend("test", b => b.AddFeature<IMemorySource>(single).AddMultiFeature<IMemorySource>(backend)),
            new FakeBackend("nvml", b => b.AddMultiFeature<IMemorySource>(extension)));

        Assert.Equal<IMemorySource>([single, extension, backend], services.GetAll<IMemorySource>());
        Assert.Same(single, services.Get<IMemorySource>());
        Assert.Empty(services.GetAll<ICpuSource>());

        services.Dispose();
        Assert.Equal(1, single.DisposeCount);
        Assert.Equal(1, extension.DisposeCount);
        Assert.Equal(1, backend.DisposeCount);
    }

    private sealed class FakeBackend(string name, Action<PlatformBuilder> configure) : IPlatformBackend
    {
        public string Name => name;

        public void Configure(PlatformBuilder builder) => configure(builder);
    }

    private sealed class DisposableSource : ICpuSource, ICpuFrequencySource, IMemorySource, IDisposable
    {
        public int DisposeCount { get; private set; }

        public bool Throw { get; init; }

        public CpuInfo Info { get; } = new("x", "", 1, 1);

        public CpuTimeFields SupportedFields => CpuTimeFields.None;

        MemoryFields IMemorySource.SupportedFields => MemoryFields.None;

        public bool TryReadTimes(Span<CpuTimes> perProcessor) => false;

        public bool TryReadFrequencies(Span<double> hertzPerProcessor) => false;

        public bool TryRead(out MemoryReading reading)
        {
            reading = default;
            return false;
        }

        public void Dispose()
        {
            DisposeCount++;
            if (Throw)
            {
                throw new InvalidOperationException("dispose failed");
            }
        }
    }

    private sealed class HostInfo : IHostInfo
    {
        public string HostName => "host";

        public string OsName => "os";

        public string OsVersion => "1";

        public DateTimeOffset? BootTime => null;
    }

    /// <summary>Value-equal disposable features (records and structs-as-keys do this).</summary>
    private sealed class EqualDisposable : IHostInfo, IMemorySource, IDisposable
    {
        public int DisposeCount { get; private set; }

        public string HostName => "host";

        public string OsName => "os";

        public string OsVersion => "1";

        public DateTimeOffset? BootTime => null;

        public MemoryFields SupportedFields => MemoryFields.None;

        public bool TryRead(out MemoryReading reading)
        {
            reading = default;
            return false;
        }

        public void Dispose() => DisposeCount++;

        public override bool Equals(object? obj) => obj is EqualDisposable;

        public override int GetHashCode() => 1;
    }
}
