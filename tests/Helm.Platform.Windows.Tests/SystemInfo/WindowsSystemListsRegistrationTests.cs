using System.Runtime.Versioning;
using Helm.Core.Diagnosis;
using Helm.Core.Platform;
using Helm.Core.SystemInfo;
using Xunit.Abstractions;

namespace Helm.Platform.Windows.Tests.SystemInfo;

[SupportedOSPlatform("windows")]
public class WindowsSystemListsRegistrationTests(ITestOutputHelper output)
{
    [WindowsFact]
    public void Backend_registers_the_system_lists_and_the_hang_detector()
    {
        using var services = PlatformBuilder.Build(new WindowsPlatform());
        foreach (var diagnostic in services.Diagnostics)
        {
            output.WriteLine("diagnostic: " + diagnostic);
        }

        Assert.True(services.Has<IServiceList>());
        Assert.True(services.Has<IServiceControl>());
        Assert.True(services.Has<IStartupItems>());
        Assert.True(services.Has<IUserSessions>());

        // The test host runs in the user's session, not as a service in session 0.
        Assert.True(services.Has<IHangDetector>());
    }
}
