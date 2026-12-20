using Helm.Core.Sensors;
using Helm.Runtime.Tests.Fakes;
using Xunit.Abstractions;

namespace Helm.Runtime.Tests;

/// <summary>Runs a real session on this machine's platform backend, in memory (no settings or history file).</summary>
public sealed class LocalSessionLiveTests(ITestOutputHelper output)
{
    [Fact]
    public void Real_session_delivers_cpu_and_memory_within_seconds()
    {
        using var session = LocalSession.Start(new LocalSessionOptions { InMemory = true });

        // CPU utilization needs two samples (a delta); the default fast interval is 1 s.
        Wait.Until(() => session.Latest.Get(SensorRole.CpuTotalUtilization).IsAvailable &&
            session.Latest.Get(SensorRole.MemoryUsed).IsAvailable, "CPU and memory values", 8000);

        var latest = session.Latest;
        var cpu = latest.Get(SensorRole.CpuTotalUtilization).Raw;
        var memory = latest.Get(SensorRole.MemoryUsed).Raw;
        var usage = session.GetResourceUsage();
        output.WriteLine($"platform {session.PlatformName}, {latest.Catalog.Sensors.Count} sensors, CPU {cpu:F1} %, " +
            $"memory used {memory / (1 << 30):F2} GiB");
        output.WriteLine($"self: CPU {usage.CpuPercentOfOneCore:F2} % of one core, private {usage.PrivateBytes >> 20} MiB, " +
            $"working set {usage.WorkingSetBytes >> 20} MiB, average tick {usage.AverageTick.TotalMilliseconds:F2} ms");
        foreach (var module in session.Modules)
        {
            output.WriteLine($"module {module.Info.Id}: enabled {module.Enabled}, loaded {module.Loaded}, " +
                $"providers [{string.Join(", ", module.ProviderNames)}]");
        }

        foreach (var diagnostic in session.Diagnostics)
        {
            output.WriteLine("diagnostic: " + diagnostic);
        }

        Assert.InRange(cpu, 0, 100);
        Assert.True(memory > 0);
        Assert.Contains(session.Modules, m => m.Info.Id == "cpu" && m.Loaded);
        Assert.True(usage.PrivateBytes > 0);
        Assert.Equal(0UL, usage.HistoryFileBytes);
    }
}
