using System.Runtime.Versioning;
using Helm.Core.Platform;
using Helm.Core.Sensors;
using Xunit.Abstractions;

namespace Helm.Platform.Windows.Tests.Sources;

[SupportedOSPlatform("windows")]
public class WindowsSourcesIntegrationTests(ITestOutputHelper output)
{
    [WindowsFact]
    public void Backend_registers_every_source()
    {
        using var services = PlatformBuilder.Build(new WindowsPlatform());
        foreach (var diagnostic in services.Diagnostics)
        {
            output.WriteLine("diagnostic: " + diagnostic);
        }

        Assert.True(services.Has<ICpuSource>());
        Assert.True(services.Has<ICpuFrequencySource>());
        Assert.True(services.Has<IMemorySource>());
        Assert.True(services.Has<IDiskSource>());
        Assert.True(services.Has<INetworkSource>());
        Assert.True(services.Has<IHostInfo>());
    }

    [WindowsFact]
    public void Backend_registers_process_metrics_connections_and_firewall()
    {
        using var services = PlatformBuilder.Build(new WindowsPlatform());
        foreach (var diagnostic in services.Diagnostics)
        {
            output.WriteLine("diagnostic: " + diagnostic);
        }

        var source = services.Get<Helm.Core.Processes.IProcessSource>();
        Assert.NotNull(source);
        Assert.Same(source, services.Get<Helm.Core.Processes.IProcessSourceOptions>());
        Assert.True(services.Has<Helm.Core.Network.INetworkConnectionSource>());
        Assert.True(services.Has<Helm.Core.Network.IFirewall>());

        var metrics = services.GetAll<Helm.Core.Processes.IProcessMetricSource>();
        var fields = metrics.Aggregate(Helm.Core.Processes.ProcessFields.None, (all, m) => all | m.Fields);
        output.WriteLine($"metric sources: {metrics.Count}, fields {fields}");
        Assert.True(fields.HasFlag(Helm.Core.Processes.ProcessFields.Gpu));
        if (Environment.IsPrivilegedProcess)
        {
            Assert.True(fields.HasFlag(Helm.Core.Processes.ProcessFields.Network));
        }
        else
        {
            Assert.False(fields.HasFlag(Helm.Core.Processes.ProcessFields.Network));
            Assert.Contains("Per-app network traffic needs HELM running as administrator (or the HELM service).",
                services.Diagnostics);
        }
    }

    [WindowsFact]
    public void Standard_providers_produce_values_through_the_sampler()
    {
        using var services = PlatformBuilder.Build(new WindowsPlatform());
        var store = new SensorSnapshotStore();
        using var sampler = new SensorSampler(services.CreateSensorProviders());
        sampler.AddSink(store);

        sampler.SampleOnce();
        Thread.Sleep(500);
        sampler.SampleOnce();

        foreach (var status in sampler.GetProviderStatuses())
        {
            output.WriteLine($"{status.Name}: {status.State}, {status.SensorCount} sensors, "
                + $"{status.LastSampleDuration.TotalMilliseconds:F3} ms {status.LastError}");
        }

        var snapshot = store.Capture();
        foreach (var role in new[]
                 {
                     SensorRole.CpuTotalUtilization, SensorRole.CpuAverageClock, SensorRole.MemoryUsed,
                     SensorRole.MemoryTotal, SensorRole.CommitTotal, SensorRole.SwapTotal,
                     SensorRole.NetworkTotalReceiveRate, SensorRole.NetworkTotalSendRate, SensorRole.DiskTotalReadRate,
                     SensorRole.DiskTotalWriteRate, SensorRole.DiskActiveTime,
                 })
        {
            var sensor = snapshot.Catalog.FindFirst(role);
            Assert.True(sensor is not null, $"no sensor with role {role}");
            var value = snapshot[sensor];
            output.WriteLine($"{role}: {SensorFormatter.Format(value, sensor)} ({sensor.Id})");
            Assert.True(value.IsAvailable, $"{role} is not available");
        }

        Assert.InRange(snapshot.Get(SensorRole.CpuTotalUtilization).Raw, 0, 100);
        Assert.InRange(snapshot.Get(SensorRole.MemoryUsed).Raw, 1, snapshot.Get(SensorRole.MemoryTotal).Raw);
        Assert.True(snapshot.Get(SensorRole.NetworkTotalReceiveRate).Raw >= 0);
        Assert.True(snapshot.Get(SensorRole.DiskTotalReadRate).Raw >= 0);
    }
}
