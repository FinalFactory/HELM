using System.Diagnostics;
using Helm.Core.Platform;
using Helm.Core.Sensors;
using Helm.Runtime.Settings;
using Helm.Runtime.Tests.Fakes;

namespace Helm.Runtime.Tests;

/// <summary>
/// <see cref="LocalSession.Start"/> returns before the platform has started (spec section 9: first frame under
/// 300 ms), and settings messages stay true after the file is fixed.
/// </summary>
public sealed class LocalSessionStartTests : IDisposable
{
    private readonly TempDirectory _dir = new();

    public void Dispose() => _dir.Dispose();

    private string SettingsPath => _dir.File("settings.toml");

    /// <summary>A platform whose start takes <paramref name="delay"/> (NVML and PDH take a few hundred milliseconds).</summary>
    private static Func<PlatformServices> SlowServices(TimeSpan delay) => () =>
    {
        Thread.Sleep(delay);
        return new FakeBackend(builder => builder.AddModule(new ModuleInfo("base", "Base", "Always there."), () =>
        {
            var provider = new FakeProvider("base", "cpu", "utilization");
            provider.Set(0, 42);
            return provider;
        })).Build();
    };

    [Fact]
    public void Start_returns_before_a_slow_platform_has_started()
    {
        var watch = Stopwatch.StartNew();
        using var session = LocalSession.Start(new LocalSessionOptions
        {
            InMemory = true,
            Services = SlowServices(TimeSpan.FromMilliseconds(500)),
        });
        var started = watch.Elapsed;
        using var arrived = new ManualResetEventSlim();
        session.SampleArrived += arrived.Set;

        Assert.True(started < TimeSpan.FromMilliseconds(50), $"Start took {started.TotalMilliseconds:F0} ms");
        // Nothing sampled yet, and nothing invented.
        Assert.Equal(0, session.Latest.Sequence);
        Assert.Empty(session.Latest.Catalog.Sensors);
        Assert.Empty(session.Processes.Processes);
        Assert.NotNull(session.Settings);
        session.SetInteractive(true);

        // The first sample comes once the platform is up.
        Assert.True(arrived.Wait(TimeSpan.FromSeconds(10)), "the first sample");
        Assert.Equal(42, session.Latest.Get(new SensorId("cpu/utilization")).Raw);
        Assert.True(watch.Elapsed >= TimeSpan.FromMilliseconds(500));
    }

    [Fact]
    public void Members_that_need_the_platform_wait_for_it()
    {
        using var session = LocalSession.Start(new LocalSessionOptions
        {
            InMemory = true,
            Services = SlowServices(TimeSpan.FromMilliseconds(200)),
        });

        Assert.Equal("fake", session.PlatformName);
        Assert.Contains(session.Modules, static m => m.Info.Id == "base");
    }

    [Fact]
    public void Dispose_during_the_start_waits_for_it_and_releases_everything()
    {
        var session = LocalSession.Start(new LocalSessionOptions
        {
            InMemory = true,
            Services = SlowServices(TimeSpan.FromMilliseconds(200)),
        });

        session.Dispose();

        Assert.Equal(0, session.GetStatistics().TickCount);
        Assert.Throws<ObjectDisposedException>(() => session.ApplySettings(new HelmSettings()));
    }

    [Fact]
    public void A_platform_that_fails_to_start_leaves_a_session_that_says_why()
    {
        using var session = LocalSession.Start(new LocalSessionOptions
        {
            InMemory = true,
            Services = static () => throw new InvalidOperationException("no WMI"),
        });

        Assert.Contains(session.Diagnostics, static d => d.Contains("no WMI", StringComparison.Ordinal));
        Assert.DoesNotContain(session.Modules, static m => m.Loaded);
    }

    [Fact]
    public void Applying_valid_settings_clears_the_message_about_a_broken_file()
    {
        File.WriteAllText(SettingsPath, "this is = = not toml");
        using var session = LocalSession.Start(new LocalSessionOptions
        {
            SettingsPath = SettingsPath,
            InMemory = true,
            Services = SlowServices(TimeSpan.Zero),
        });
        Assert.Contains(session.Diagnostics, static d => d.StartsWith("Settings file not used", StringComparison.Ordinal));

        var next = session.Settings;
        next.Display.Accent = "#010203";
        Assert.True(session.ApplySettings(next).Succeeded);

        Assert.DoesNotContain(session.Diagnostics, static d => d.StartsWith("Settings file", StringComparison.Ordinal));
    }

    [Fact]
    public void Applying_modules_also_clears_the_message_about_a_broken_file()
    {
        File.WriteAllText(SettingsPath, "this is = = not toml");
        using var session = LocalSession.Start(new LocalSessionOptions
        {
            SettingsPath = SettingsPath,
            InMemory = true,
            Services = SlowServices(TimeSpan.Zero),
        });

        session.ApplyModules(new Dictionary<string, bool> { ["base"] = true });

        Assert.DoesNotContain(session.Diagnostics, static d => d.StartsWith("Settings file", StringComparison.Ordinal));
    }
}
