using System.Diagnostics;
using System.Runtime.Versioning;
using Helm.Core.SystemInfo;
using Helm.Platform.Windows.SystemInfo;
using Microsoft.Win32;
using Xunit.Abstractions;
using static Helm.Platform.Windows.Interop.NativeMethods;

namespace Helm.Platform.Windows.Tests.SystemInfo;

[SupportedOSPlatform("windows")]
public class WindowsServiceListTests(ITestOutputHelper output)
{
    [WindowsFact]
    public void Lists_core_services_with_plausible_fields()
    {
        var list = new WindowsServiceList();
        var watch = Stopwatch.StartNew();
        var services = list.GetServices();
        watch.Stop();
        output.WriteLine($"{services.Count} services in {watch.Elapsed.TotalMilliseconds:F1} ms");
        foreach (var group in services.GroupBy(s => (s.State, s.StartMode)).OrderBy(g => g.Key.ToString()))
        {
            output.WriteLine($"{group.Key}: {group.Count()}");
        }

        Assert.True(services.Count > 50, $"only {services.Count} services");
        Assert.Equal(services.Count, services.Select(s => s.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count());

        foreach (var name in new[] { "EventLog", "Winmgmt", "RpcSs" })
        {
            var service = services.Single(s => string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase));
            output.WriteLine($"{service}");
            Assert.Equal(ServiceState.Running, service.State);
            Assert.Equal(ServiceStartMode.Automatic, service.StartMode);
            Assert.NotNull(service.ProcessId);
            Assert.True(service.ProcessId > 0);
            Assert.False(string.IsNullOrWhiteSpace(service.DisplayName));
            Assert.False(service.DisplayName.StartsWith('@'));
            Assert.NotNull(service.Description);
            Assert.False(service.Description.StartsWith('@'));
            Assert.Contains("svchost.exe", service.ExecutablePath, StringComparison.OrdinalIgnoreCase);
            Assert.NotNull(service.Account);
        }

        // Stopped services have no process; every listed mode is a known one for services that could be read.
        Assert.All(services.Where(s => s.State == ServiceState.Stopped), s => Assert.Null(s.ProcessId));
        Assert.Contains(services, s => s.StartMode == ServiceStartMode.Manual);
        Assert.Contains(services, s => s.StartMode == ServiceStartMode.Disabled);
        Assert.Contains(services, s => s.StartMode == ServiceStartMode.AutomaticDelayed);
        // Every Windows 10/11 install has manual trigger-start services (W32Time, BthAvctpSvc, …).
        Assert.Contains(services, s => s.StartMode == ServiceStartMode.TriggerStart);
        Assert.All(services, s => Assert.False(s.Description?.StartsWith('@') ?? false, s.Name));
    }

    [WindowsFact]
    public void Repeated_listings_reuse_the_cached_configuration_and_agree()
    {
        var list = new WindowsServiceList();
        var watch = Stopwatch.StartNew();
        var first = list.GetServices();
        var firstTime = watch.Elapsed;
        var firstQueries = list.LastConfigQueries;

        watch.Restart();
        var second = list.GetServices();
        var secondTime = watch.Elapsed;
        output.WriteLine($"first {firstTime.TotalMilliseconds:F1} ms ({firstQueries} configuration reads), "
            + $"second {secondTime.TotalMilliseconds:F1} ms ({list.LastConfigQueries} configuration reads)");

        Assert.Equal(first.Count, firstQueries);

        // Only services whose key is unreadable or whose configuration is denied are read again.
        Assert.True(list.LastConfigQueries < first.Count / 10, $"{list.LastConfigQueries} reads");

        var before = first.ToDictionary(s => s.Name, StringComparer.OrdinalIgnoreCase);
        var same = 0;
        foreach (var service in second)
        {
            if (before.TryGetValue(service.Name, out var earlier))
            {
                same++;
                Assert.Equal(earlier.StartMode, service.StartMode);
                Assert.Equal(earlier.Description, service.Description);
                Assert.Equal(earlier.Account, service.Account);
                Assert.Equal(earlier.ExecutablePath, service.ExecutablePath);
            }
        }

        // Per-user service instances may come and go, so allow a small difference.
        Assert.True(same >= first.Count - 5);
    }

    [WindowsFact]
    public void Indirect_descriptions_are_resolved_like_the_service_manager_does()
    {
        using var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\EventLog");
        var raw = key?.GetValue("Description") as string;
        Assert.NotNull(raw);
        output.WriteLine(raw);

        var resolved = WindowsServiceList.ResolveIndirect(raw);
        var listed = new WindowsServiceList().GetServices().Single(s => s.Name == "EventLog").Description;
        Assert.NotNull(resolved);
        Assert.False(resolved.StartsWith('@'));
        Assert.Equal(listed, resolved);
    }

    [WindowsFact]
    public void Unresolvable_indirect_strings_become_null_and_plain_text_is_kept()
    {
        Assert.Null(WindowsServiceList.ResolveIndirect(@"@%SystemRoot%\system32\helm-does-not-exist.dll,-100"));
        Assert.Null(WindowsServiceList.ResolveIndirect(null));
        Assert.Equal("Plain text", WindowsServiceList.ResolveIndirect("Plain text"));
    }

    [Theory]
    [InlineData(ServiceStopped, 0u, ServiceState.Stopped)]
    [InlineData(ServiceStopped, 1077u, ServiceState.Stopped)]
    [InlineData(ServiceStopped, 1066u, ServiceState.Failed)]
    [InlineData(ServiceStopped, 5u, ServiceState.Failed)]
    [InlineData(ServiceStartPending, 0u, ServiceState.Starting)]
    [InlineData(ServiceContinuePending, 0u, ServiceState.Starting)]
    [InlineData(ServiceStopPending, 0u, ServiceState.Stopping)]
    [InlineData(ServicePausePending, 0u, ServiceState.Pausing)]
    [InlineData(ServiceRunning, 0u, ServiceState.Running)]
    [InlineData(ServicePaused, 0u, ServiceState.Paused)]
    [InlineData(99u, 0u, ServiceState.Unknown)]
    public void States_map_to_the_contract(uint state, uint exitCode, ServiceState expected) =>
        Assert.Equal(expected, WindowsServiceList.ToState(state, exitCode));

    [Theory]
    [InlineData(ServiceBootStart, false, false, ServiceStartMode.Automatic)]
    [InlineData(ServiceSystemStart, false, false, ServiceStartMode.Automatic)]
    [InlineData(ServiceAutoStart, false, false, ServiceStartMode.Automatic)]
    [InlineData(ServiceAutoStart, true, false, ServiceStartMode.AutomaticDelayed)]
    // "Automatic (Trigger Start)" starts with the machine anyway: the boot start is what matters.
    [InlineData(ServiceAutoStart, false, true, ServiceStartMode.Automatic)]
    [InlineData(ServiceAutoStart, true, true, ServiceStartMode.AutomaticDelayed)]
    [InlineData(ServiceDemandStart, false, false, ServiceStartMode.Manual)]
    // "Manual (Trigger Start)": starts by itself when a trigger fires (device, network, group policy, …).
    [InlineData(ServiceDemandStart, false, true, ServiceStartMode.TriggerStart)]
    [InlineData(ServiceDisabled, false, false, ServiceStartMode.Disabled)]
    [InlineData(ServiceDisabled, false, true, ServiceStartMode.Disabled)]
    [InlineData(7u, false, false, ServiceStartMode.Unknown)]
    public void Start_types_map_to_the_contract(uint startType, bool delayed, bool triggered,
        ServiceStartMode expected) =>
        Assert.Equal(expected, WindowsServiceList.ToStartMode(startType, delayed, triggered));
}
