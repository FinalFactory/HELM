using System.Runtime.CompilerServices;
using static Helm.Platform.Windows.Interop.NativeMethods;

namespace Helm.Platform.Windows.Tests.SystemInfo;

/// <summary>Sizes and offsets from winsvc.h and wtsapi32.h for 64-bit Windows.</summary>
public class SystemInfoStructLayoutTests
{
    [WindowsFact]
    public void Service_structs_match_winsvc()
    {
        Assert.Equal(8, nint.Size);
        Assert.Equal(36, Unsafe.SizeOf<ServiceStatusProcess>());
        Assert.Equal(56, Unsafe.SizeOf<EnumServiceStatusProcess>());
        Assert.Equal(64, Unsafe.SizeOf<QueryServiceConfig>());
        Assert.Equal(28, Unsafe.SizeOf<ServiceStatus>());
    }

    [WindowsFact]
    public unsafe void Service_offsets_match_winsvc()
    {
        var entry = default(EnumServiceStatusProcess);
        var start = (byte*)&entry;
        Assert.Equal(0, (byte*)&entry.ServiceName - start);
        Assert.Equal(8, (byte*)&entry.DisplayName - start);
        Assert.Equal(16, (byte*)&entry.Status - start);
        Assert.Equal(20, (byte*)&entry.Status.CurrentState - start);
        Assert.Equal(28, (byte*)&entry.Status.Win32ExitCode - start);
        Assert.Equal(44, (byte*)&entry.Status.ProcessId - start);
        Assert.Equal(48, (byte*)&entry.Status.ServiceFlags - start);

        var config = default(QueryServiceConfig);
        start = (byte*)&config;
        Assert.Equal(4, (byte*)&config.StartType - start);
        Assert.Equal(16, (byte*)&config.BinaryPathName - start);
        Assert.Equal(24, (byte*)&config.LoadOrderGroup - start);
        Assert.Equal(32, (byte*)&config.TagId - start);
        Assert.Equal(40, (byte*)&config.Dependencies - start);
        Assert.Equal(48, (byte*)&config.ServiceStartName - start);
        Assert.Equal(56, (byte*)&config.DisplayName - start);
    }

    [WindowsFact]
    public unsafe void Session_structs_match_wtsapi32()
    {
        Assert.Equal(24, Unsafe.SizeOf<WtsSessionInfo>());
        var session = default(WtsSessionInfo);
        var start = (byte*)&session;
        Assert.Equal(8, (byte*)&session.WinStationName - start);
        Assert.Equal(16, (byte*)&session.State - start);

        Assert.Equal(216, sizeof(WtsInfo));
        var info = default(WtsInfo);
        start = (byte*)&info;
        Assert.Equal(32, (byte*)info.WinStationName - start);
        Assert.Equal(96, (byte*)info.Domain - start);
        Assert.Equal(130, (byte*)info.UserName - start);
        Assert.Equal(176, (byte*)&info.ConnectTime - start);
        Assert.Equal(200, (byte*)&info.LogonTime - start);
        Assert.Equal(208, (byte*)&info.CurrentTime - start);
    }
}
