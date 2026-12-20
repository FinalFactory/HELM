using Helm.Core.Network;
using Helm.Core.Platform;
using Helm.Core.Processes;
using Helm.Platform.Linux.Tests.Processes;

namespace Helm.Platform.Linux.Tests.Network;

/// <summary>What <see cref="LinuxActivity"/> registers for a fixture tree (netlink only exists on a real kernel).</summary>
public sealed class LinuxActivityRegistrationTests
{
    [Fact]
    public void Gpu_and_connection_features_are_registered_and_disposed_together()
    {
        using var tree = ProcessFixture.CopyOfCaptured();
        tree.Write("sys/class/drm/renderD128", "");
        tree.Write("sys/class/drm/card1-DP-1", "");
        tree.Write("proc/net/tcp", File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "network",
            "proc-net-tcp.txt")));
        var services = PlatformBuilder.Build(new Backend(tree.Options));

        var metrics = services.GetAll<IProcessMetricSource>();
        Assert.Contains(metrics, m => m.Fields == ProcessFields.Gpu);
        // sock_diag needs a Linux kernel; the fixture's /proc/net still gives connections.
        Assert.Equal(OperatingSystem.IsLinux(), metrics.Any(m => m.Fields == ProcessFields.Network));
        Assert.True(services.Has<INetworkConnectionSource>());
        Assert.NotEmpty(services.Get<INetworkConnectionSource>()!.GetConnections());
        if (!OperatingSystem.IsLinux())
        {
            Assert.Contains(services.Diagnostics, d => d.StartsWith("Per-process network traffic not available",
                StringComparison.Ordinal));
            Assert.Contains(services.Diagnostics, d => d.StartsWith("Connections are read from",
                StringComparison.Ordinal));
            Assert.False(services.Has<IFirewall>());
        }

        // The shared descriptor index is released by the last feature that holds it.
        services.Dispose();
    }

    [Fact]
    public void Without_a_drm_device_there_is_no_gpu_source_and_a_reason()
    {
        using var tree = ProcessFixture.CopyOfCaptured();
        using var services = PlatformBuilder.Build(new Backend(tree.Options));

        Assert.DoesNotContain(services.GetAll<IProcessMetricSource>(), m => m.Fields == ProcessFields.Gpu);
        Assert.Contains(services.Diagnostics, d => d.StartsWith("Per-process GPU use: no DRM device",
            StringComparison.Ordinal));
    }

    [Fact]
    public void Without_procfs_nothing_is_registered_but_the_reason()
    {
        using var services = PlatformBuilder.Build(new Backend(new LinuxPlatformOptions
        {
            ProcRoot = Path.Combine(Path.GetTempPath(), "helm-no-proc-" + Guid.NewGuid().ToString("N")),
        }));

        Assert.Empty(services.GetAll<IProcessMetricSource>());
        Assert.False(services.Has<INetworkConnectionSource>());
        Assert.Contains(services.Diagnostics, d => d.Contains("cannot be listed", StringComparison.Ordinal));
    }

    private sealed class Backend(LinuxPlatformOptions options) : IPlatformBackend
    {
        public string Name => "linux-activity-fixture";

        public void Configure(PlatformBuilder builder) => LinuxActivity.Register(builder, options);
    }
}
