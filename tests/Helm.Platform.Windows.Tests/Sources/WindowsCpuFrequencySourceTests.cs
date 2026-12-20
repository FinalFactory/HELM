using System.Runtime.Versioning;
using Helm.Platform.Windows.Sources;
using Xunit.Abstractions;
using static Helm.Platform.Windows.Interop.NativeMethods;

namespace Helm.Platform.Windows.Tests.Sources;

[SupportedOSPlatform("windows")]
public class WindowsCpuFrequencySourceTests(ITestOutputHelper output)
{
    [WindowsFact]
    public void Clocks_are_plausible_for_every_processor()
    {
        var groups = ProcessorGroups.Query();
        using var source = WindowsCpuFrequencySource.TryCreate(groups, out var reason);
        Assert.True(source is not null, reason);

        var hertz = new double[groups.LogicalProcessorCount];
        Thread.Sleep(250);
        Assert.True(source.TryReadFrequencies(hertz));

        output.WriteLine("PDH: " + string.Join(" ", hertz.Select(static h => (h / 1e6).ToString("F0",
            System.Globalization.CultureInfo.InvariantCulture))));
        Assert.All(hertz, static h => Assert.InRange(h, 100e6, 8e9));
    }

    /// <summary>
    /// Compares the two candidate APIs under a varying load and logs both. The PDH value must vary between
    /// processors or reads (boost and idle clocks); CallNtPowerInformation is only logged.
    /// </summary>
    [WindowsFact]
    public unsafe void Pdh_clocks_follow_load_while_power_information_is_logged()
    {
        var groups = ProcessorGroups.Query();
        using var source = WindowsCpuFrequencySource.TryCreate(groups, out var reason);
        Assert.True(source is not null, reason);
        var count = groups.LogicalProcessorCount;
        var hertz = new double[count];
        var power = new ProcessorPowerInformation[count];

        var distinct = new HashSet<long>();
        var distinctPower = new HashSet<uint>();
        for (var round = 0; round < 4; round++)
        {
            using var load = round % 2 == 1 ? StartLoad(TimeSpan.FromMilliseconds(600)) : null;
            Thread.Sleep(300);
            Assert.True(source.TryReadFrequencies(hertz));
            int status;
            fixed (ProcessorPowerInformation* pointer = power)
            {
                status = CallNtPowerInformationForProcessors(PowerInformationLevelProcessorInformation, null, 0,
                    pointer, (uint)(count * sizeof(ProcessorPowerInformation)));
            }

            output.WriteLine($"round {round} ({(load is null ? "idle" : "load")}):");
            output.WriteLine("  PDH MHz:     " + string.Join(" ", hertz.Select(static h => ((long)(h / 1e6))
                .ToString(System.Globalization.CultureInfo.InvariantCulture))));
            output.WriteLine($"  Power status {status:X8}, CurrentMhz: " + string.Join(" ", power.Select(
                static p => p.CurrentMhz.ToString(System.Globalization.CultureInfo.InvariantCulture))) +
                $" (MaxMhz {power[0].MaxMhz}, MhzLimit {power[0].MhzLimit})");
            foreach (var h in hertz)
            {
                distinct.Add((long)(h / 1e6));
            }

            foreach (var p in power)
            {
                distinctPower.Add(p.CurrentMhz);
            }
        }

        output.WriteLine($"distinct PDH values: {distinct.Count}; distinct CurrentMhz values: {distinctPower.Count}");
        Assert.True(distinct.Count > 1, "PDH clocks never changed");
    }

    [WindowsFact]
    public void Warm_TryReadFrequencies_allocates_nothing()
    {
        var groups = ProcessorGroups.Query();
        using var source = WindowsCpuFrequencySource.TryCreate(groups, out var reason);
        Assert.True(source is not null, reason);
        var hertz = new double[groups.LogicalProcessorCount];
        var allocated = SourceTestHelpers.MeasureAllocations(() => source.TryReadFrequencies(hertz), 50);
        Assert.Equal(0, allocated);
    }

    [WindowsFact]
    public void Read_cost_is_reported()
    {
        var groups = ProcessorGroups.Query();
        using var source = WindowsCpuFrequencySource.TryCreate(groups, out var reason);
        Assert.True(source is not null, reason);
        var hertz = new double[groups.LogicalProcessorCount];
        source.TryReadFrequencies(hertz);
        var start = System.Diagnostics.Stopwatch.GetTimestamp();
        const int reads = 50;
        for (var i = 0; i < reads; i++)
        {
            source.TryReadFrequencies(hertz);
        }

        var perRead = System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds / reads;
        output.WriteLine($"TryReadFrequencies: {perRead:F3} ms per read");
        Assert.True(perRead < 20);
    }

    private static CancellationTokenSource StartLoad(TimeSpan duration)
    {
        var cancel = new CancellationTokenSource(duration);
        for (var i = 0; i < Environment.ProcessorCount; i++)
        {
            var token = cancel.Token;
            new Thread(() =>
            {
                var x = 0UL;
                while (!token.IsCancellationRequested)
                {
                    x = (x * 6364136223846793005UL) + 1442695040888963407UL;
                }

                GC.KeepAlive(x);
            }) { IsBackground = true }.Start();
        }

        return cancel;
    }
}
