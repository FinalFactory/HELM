using Helm.App.Services;

namespace Helm.App.Tests.Shell;

public sealed class AppRestartTests
{
    [Fact]
    public void Restart_shuts_down_first_then_starts_the_same_program_with_the_same_arguments()
    {
        var order = new List<string>();
        var restart = new AppRestart("C:/apps/helm/helm.exe", ["--demo", "--profile", "x y"],
            (path, args) => order.Add("launch " + path + " " + string.Join("|", args)),
            afterExit =>
            {
                order.Add("shutdown");
                afterExit();
                return true;
            });

        Assert.True(restart.IsAvailable);
        Assert.True(restart.Restart());

        Assert.Equal(["shutdown", "launch C:/apps/helm/helm.exe --demo|--profile|x y"], order);
        Assert.True(restart.IsRestarting);
        Assert.False(restart.Restart()); // already under way: no second process
        Assert.Equal(2, order.Count);
    }

    [Fact]
    public void A_cancelled_shutdown_starts_nothing_and_can_be_retried()
    {
        var fake = new TestRestart(cancelShutdown: true);

        Assert.False(fake.Restart.Restart());

        Assert.Empty(fake.Launches);
        Assert.False(fake.Restart.IsRestarting);
        Assert.False(fake.Restart.Restart());
        Assert.Equal(2, fake.Shutdowns);
    }

    [Fact]
    public void Without_a_known_executable_restart_is_unavailable()
    {
        var fake = new TestRestart(executable: null);

        Assert.False(fake.Restart.IsAvailable);
        Assert.False(fake.Restart.Restart());
        Assert.Equal(0, fake.Shutdowns);
    }

    [Fact]
    public void Command_line_keeps_the_assembly_under_the_dotnet_host()
    {
        var (exe, args) = AppRestart.CommandLine("/usr/share/dotnet/dotnet", ["/opt/helm/helm.dll", "--demo"], null);
        Assert.Equal("/usr/share/dotnet/dotnet", exe);
        Assert.Equal(["/opt/helm/helm.dll", "--demo"], args);

        var (apphost, apphostArgs) = AppRestart.CommandLine(@"C:\apps\helm.exe", [@"C:\apps\helm.dll", "--demo"],
            ["--demo"]);
        Assert.Equal(@"C:\apps\helm.exe", apphost);
        Assert.Equal(["--demo"], apphostArgs);

        var (aot, aotArgs) = AppRestart.CommandLine("/opt/helm/helm", ["/opt/helm/helm"], []);
        Assert.Equal("/opt/helm/helm", aot);
        Assert.Empty(aotArgs);
    }
}
