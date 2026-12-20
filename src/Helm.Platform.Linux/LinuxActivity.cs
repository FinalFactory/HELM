using Helm.Core.Network;
using Helm.Core.Platform;
using Helm.Core.Processes;
using Helm.Platform.Linux.Firewall;
using Helm.Platform.Linux.Gpu;
using Helm.Platform.Linux.Network;
using Helm.Platform.Linux.Processes;
using Helm.Platform.Linux.SystemInfo;

namespace Helm.Platform.Linux;

/// <summary>
/// Registers what HELM learns from process descriptor tables and the socket table: per-process GPU use (DRM
/// fdinfo), per-process TCP traffic and the connection list (sock_diag), and the firewall (nftables/ufw/firewalld).
/// </summary>
/// <remarks>
/// The three descriptor users share one <see cref="ProcessDescriptorIndex"/>, so a process's descriptor table is
/// read once for all of them. Each feature holds a reference and the index closes with the last one.
/// </remarks>
internal static class LinuxActivity
{
    public static void Register(PlatformBuilder builder, LinuxPlatformOptions options, ICommandRunner? runner = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(options);
        using var index = ProcessDescriptorIndex.TryCreate(options);
        if (index is null)
        {
            builder.AddDiagnostic(
                $"Per-process GPU and network use, connections: {options.ProcRoot} cannot be listed.");
        }
        else
        {
            RegisterGpu(builder, options, index);
            RegisterNetwork(builder, options, index);
        }

        RegisterFirewall(builder, options, runner ?? ProcessCommandRunner.Instance);
    }

    private static void RegisterGpu(PlatformBuilder builder, LinuxPlatformOptions options,
        ProcessDescriptorIndex index)
    {
        if (!HasDrmDevice(options))
        {
            builder.AddDiagnostic("Per-process GPU use: no DRM device in " +
                Path.Join(options.SysRoot, "class", "drm") + " (no GPU driver with a DRM node).");
            return;
        }

        builder.AddMultiFeature<IProcessMetricSource>(new LinuxProcessGpuSource(index));
        if (!index.IsPrivileged)
        {
            builder.AddDiagnostic("Per-process GPU use: only this user's processes can be read without root; " +
                "others show as unavailable.");
        }
    }

    private static void RegisterNetwork(PlatformBuilder builder, LinuxPlatformOptions options,
        ProcessDescriptorIndex index)
    {
        var traffic = new LinuxSocketTable(options.ProcRoot);
        if (traffic.UsesNetlink)
        {
            builder.AddMultiFeature<IProcessMetricSource>(new LinuxProcessNetworkSource(traffic, index));
            builder.AddDiagnostic("Per-process network traffic covers TCP only (the kernel keeps no per-socket UDP " +
                "byte counters)" +
                (index.IsPrivileged ? "." : "; only this user's processes are attributed without root."));
        }
        else
        {
            traffic.Dispose();
            builder.AddDiagnostic($"Per-process network traffic not available: netlink sock_diag could not be " +
                $"opened (errno {traffic.NetlinkError}).");
        }

        var connections = new LinuxSocketTable(options.ProcRoot);
        if (connections.UsesNetlink || connections.HasProcFiles)
        {
            builder.AddFeature<INetworkConnectionSource>(new LinuxConnectionSource(connections, index));
            if (!connections.UsesNetlink)
            {
                builder.AddDiagnostic($"Connections are read from {options.ProcRoot}/net (netlink sock_diag " +
                    $"unavailable, errno {connections.NetlinkError}): no per-connection byte counts.");
            }
        }
        else
        {
            connections.Dispose();
            builder.AddDiagnostic(
                $"Connections not available: neither netlink sock_diag nor {options.ProcRoot}/net/tcp.");
        }
    }

    private static void RegisterFirewall(PlatformBuilder builder, LinuxPlatformOptions options,
        ICommandRunner runner)
    {
        // Firewall tools are looked up at their real paths: only meaningful on a real Linux system.
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        var isRoot = ProcessNative.IsSupported && ProcessNative.GetEffectiveUserId() == 0;
        if (LinuxFirewall.TryCreate(options, runner, isRoot) is { } firewall)
        {
            builder.AddFeature<IFirewall>(firewall);
        }
        else
        {
            builder.AddDiagnostic("Firewall: none of nft, ufw or firewalld is installed.");
        }
    }

    private static bool HasDrmDevice(LinuxPlatformOptions options)
    {
        try
        {
            var drm = Path.Join(options.SysRoot, "class", "drm");
            return Directory.Exists(drm) && Directory.EnumerateFileSystemEntries(drm).Any(entry =>
                DescriptorTarget.IsDrmDevice(
                    System.Text.Encoding.UTF8.GetBytes("/dev/dri/" + Path.GetFileName(entry))));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
