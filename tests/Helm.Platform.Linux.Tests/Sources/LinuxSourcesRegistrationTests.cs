using Helm.Core.Platform;
using Helm.Core.Sensors;

namespace Helm.Platform.Linux.Tests.Sources;

public sealed class LinuxSourcesRegistrationTests
{
    [Fact]
    public void Server_fixture_registers_every_source_without_diagnostics()
    {
        using var services = PlatformBuilder.Build(new SourcesOnlyBackend(FixtureTree.Captured("server")));

        Assert.True(services.Has<ICpuSource>());
        Assert.True(services.Has<ICpuFrequencySource>());
        Assert.True(services.Has<IMemorySource>());
        Assert.True(services.Has<IDiskSource>());
        Assert.True(services.Has<INetworkSource>());
        Assert.True(services.Has<IHostInfo>());
        Assert.Empty(services.Diagnostics);
    }

    [Fact]
    public void Missing_cpufreq_is_reported_as_a_diagnostic()
    {
        using var services = PlatformBuilder.Build(new SourcesOnlyBackend(FixtureTree.Captured("wsl")));

        Assert.True(services.Has<ICpuSource>());
        Assert.False(services.Has<ICpuFrequencySource>());
        var diagnostic = Assert.Single(services.Diagnostics);
        Assert.Contains("cpufreq", diagnostic, StringComparison.Ordinal);
    }

    [Fact]
    public void Empty_tree_registers_only_host_info_and_explains_the_rest()
    {
        using var tree = FixtureTree.Empty();

        using var services = PlatformBuilder.Build(new SourcesOnlyBackend(tree.Options));

        Assert.False(services.Has<ICpuSource>());
        Assert.False(services.Has<IMemorySource>());
        Assert.False(services.Has<IDiskSource>());
        Assert.False(services.Has<INetworkSource>());
        Assert.True(services.Has<IHostInfo>());
        Assert.False(services.Has<Helm.Core.Processes.IProcessSource>());
        Assert.Equal(5, services.Diagnostics.Count);
        Assert.Contains(services.Diagnostics, d => d.Contains("meminfo", StringComparison.Ordinal));
    }

    [Fact]
    public void One_failing_registration_does_not_stop_the_others()
    {
        // An extension that already registered a network source makes the Linux one throw on AddFeature.
        using var services = PlatformBuilder.Build(new SourcesOnlyBackend(FixtureTree.Captured("server")),
            new NetworkExtension());

        Assert.IsType<NetworkExtension>(services.Get<INetworkSource>());
        Assert.True(services.Has<ICpuSource>());
        Assert.True(services.Has<IDiskSource>());
        Assert.True(services.Has<IHostInfo>());
        var diagnostic = Assert.Single(services.Diagnostics);
        Assert.StartsWith("Network I/O not available: InvalidOperationException", diagnostic, StringComparison.Ordinal);
    }

    [Fact]
    public void Standard_providers_compute_values_from_the_sources()
    {
        using var tree = FixtureTree.CopyOf("server");
        using var services = PlatformBuilder.Build(new SourcesOnlyBackend(tree.Options));
        var sink = new RoleSink();
        using var sampler = new SensorSampler(services.CreateSensorProviders());
        sampler.AddSink(sink);
        sampler.SampleOnce();

        // cpu0 gets 300 user and 100 idle jiffies; every other processor is unchanged, so it has no delta.
        LinuxDiskSourceTests.Replace(tree, "proc/stat", "cpu0 1000 10 500 10000", "cpu0 1300 10 500 10100");
        LinuxDiskSourceTests.Replace(tree, "proc/net/dev", "enp3s0:123456789012", "enp3s0:123457789012");
        Thread.Sleep(50);
        sampler.SampleOnce();

        Assert.Equal(75.0, sink.Values[SensorRole.CpuTotalUtilization], 6);
        Assert.Equal((32768000.0 - 20000000.0) * 1024, sink.Values[SensorRole.MemoryUsed]);
        Assert.True(sink.Values[SensorRole.NetworkTotalReceiveRate] > 0);
        Assert.Equal(0.0, sink.Values[SensorRole.NetworkTotalSendRate]);
        Assert.Equal(0.0, sink.Values[SensorRole.DiskTotalReadRate]);
        Assert.Equal(3_600_000_000.0, sink.Values[SensorRole.CpuCoreClock]);
        Assert.Equal((3.6e9 + 1.2e9 + 2.4e9) / 3, sink.Values[SensorRole.CpuAverageClock], 3);
    }

    /// <summary>Registers only the domain sources, so these tests do not depend on the platform providers.</summary>
    private sealed class SourcesOnlyBackend(LinuxPlatformOptions options) : IPlatformBackend
    {
        public string Name => "linux-sources-test";

        public void Configure(PlatformBuilder builder) => LinuxSources.Register(builder, options);
    }

    private sealed class NetworkExtension : IPlatformBackend, INetworkSource
    {
        public string Name => "network-extension";

        public IReadOnlyList<NetworkInterfaceInfo> Interfaces => [];

        public NetworkCounterFields SupportedFields => NetworkCounterFields.None;

        public void Configure(PlatformBuilder builder) => builder.AddFeature<INetworkSource>(this);

        public DeviceReadStatus Read(Span<NetworkCounters> counters) => DeviceReadStatus.Ok;
    }
}

/// <summary>Keeps the latest value of the first sensor of every role.</summary>
internal sealed class RoleSink : ISampleSink
{
    public Dictionary<SensorRole, double> Values { get; } = [];

    public void OnSample(in SampleFrame frame)
    {
        Values.Clear();
        foreach (var sensor in frame.Catalog.Sensors)
        {
            if (sensor.Role != SensorRole.None && !Values.ContainsKey(sensor.Role))
            {
                Values[sensor.Role] = frame[sensor].Raw;
            }
        }
    }
}
