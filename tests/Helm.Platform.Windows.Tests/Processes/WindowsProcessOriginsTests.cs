using System.Diagnostics;
using System.Runtime.Versioning;
using Helm.Core.Processes;
using Helm.Core.SystemInfo;
using Helm.Platform.Windows.Processes;
using Helm.Platform.Windows.SystemInfo;
using Helm.Platform.Windows.Tests.Providers.D3dkmt;
using Xunit.Abstractions;

namespace Helm.Platform.Windows.Tests.Processes;

[SupportedOSPlatform("windows")]
public sealed class WindowsProcessOriginsTests(ITestOutputHelper output)
{
    [WindowsFact]
    public void A_service_host_names_its_running_services()
    {
        var running = new WindowsServiceList().GetServices()
            .Where(static s => s is { State: ServiceState.Running, ProcessId: not null })
            .ToList();
        Assert.NotEmpty(running);
        var origins = new WindowsProcessOrigins(TimeProvider.System);

        var service = running[0];
        var services = origins.ServicesOf(service.ProcessId!.Value, 0);
        output.WriteLine($"{service.Name} in {service.ProcessId}: {services}");

        Assert.NotNull(services);
        Assert.Contains(service.Name, services.Split(", "), StringComparer.OrdinalIgnoreCase);
        Assert.Null(origins.ServicesOf(Environment.ProcessId, 0));
    }

    [WindowsFact]
    public void Services_are_listed_again_when_stale_or_when_the_process_is_newer_than_the_list()
    {
        var clock = new ManualTimeProvider();
        var origins = new WindowsProcessOrigins(clock);

        origins.ServicesOf(Environment.ProcessId, 0);
        origins.ServicesOf(Environment.ProcessId, 0);
        Assert.Equal(1, origins.ServiceListings);

        clock.Advance(TimeSpan.FromSeconds(6));
        origins.ServicesOf(Environment.ProcessId, 0);
        Assert.Equal(2, origins.ServiceListings);

        // Started after the list was taken: it cannot be in it yet.
        origins.ServicesOf(Environment.ProcessId, DateTime.UtcNow.AddMinutes(1).Ticks);
        Assert.Equal(3, origins.ServiceListings);
    }

    [WindowsFact]
    public void The_session_user_is_the_logged_on_user_and_session_zero_has_none()
    {
        var origins = new WindowsProcessOrigins(TimeProvider.System);
        using var self = Process.GetCurrentProcess();

        Assert.Null(origins.SessionUserOf(0));
        if (self.SessionId == 0)
        {
            output.WriteLine("Skipped: the test host runs in session 0 (a service or CI agent).");
            return;
        }

        Assert.Equal(Environment.UserName, origins.SessionUserOf((uint)self.SessionId), StringComparer.OrdinalIgnoreCase);
    }

    [WindowsFact]
    public void Details_carry_the_session_user_and_the_services_even_without_a_process_handle()
    {
        var host = new WindowsServiceList().GetServices()
            .First(static s => s is { State: ServiceState.Running, ProcessId: not null });
        using var source = WindowsProcessSource.Create();
        var processes = new List<ProcessCounters>();
        Assert.True(source.Read(processes));
        var counters = processes.Single(p => p.ProcessId == host.ProcessId);

        source.TryGetDetails(counters.ProcessId, counters.StartTimeTicks, out var details);

        Assert.NotNull(details);
        Assert.NotNull(details.Services);
        Assert.Contains(host.Name, details.Services.Split(", "), StringComparer.OrdinalIgnoreCase);
        if (counters.SessionId == 0)
        {
            Assert.Null(details.SessionUserName);
        }

        var self = processes.Single(p => p.ProcessId == Environment.ProcessId);
        Assert.True(source.TryGetDetails(self.ProcessId, self.StartTimeTicks, out var own));
        Assert.Null(own.Services);
        if (self.SessionId != 0)
        {
            Assert.Equal(Environment.UserName, own.SessionUserName, StringComparer.OrdinalIgnoreCase);
        }
    }
}
