using Helm.Platform.Linux.Sources;

namespace Helm.Platform.Linux.Tests.Sources;

public sealed class LinuxCpuFrequencySourceTests
{
    private static readonly int[] ServerCpus = [0, 1, 2, 3, 8, 9, 10, 11];

    [Fact]
    public void Clocks_are_converted_to_hertz_and_missing_ones_are_NaN()
    {
        using var source = LinuxCpuFrequencySource.TryCreate(FixtureTree.Captured("server"), ServerCpus);

        Assert.NotNull(source);
        var hertz = new double[8];
        Assert.True(source.TryReadFrequencies(hertz));
        Assert.Equal(3_600_000_000.0, hertz[0]);
        Assert.Equal(1_200_000_000.0, hertz[1]);
        Assert.True(double.IsNaN(hertz[2])); // No cpufreq directory.
        Assert.True(double.IsNaN(hertz[3])); // Offline.
        Assert.Equal(2_400_000_000.0, hertz[4]); // cpu8
        Assert.True(double.IsNaN(hertz[5])); // cpu9 reads "<unknown>".
        Assert.True(double.IsNaN(hertz[6]));
        Assert.True(double.IsNaN(hertz[7]));
    }

    [Fact]
    public void No_cpufreq_at_all_yields_no_source()
    {
        // The captured WSL2 container has no cpufreq, like most VMs.
        Assert.Null(LinuxCpuFrequencySource.TryCreate(FixtureTree.Captured("wsl"), Enumerable.Range(0, 32).ToArray()));
    }

    [Fact]
    public void Unreadable_values_report_failure_and_NaN()
    {
        using var tree = FixtureTree.Empty().Write("sys/devices/system/cpu/cpu0/cpufreq/scaling_cur_freq", "1000\n");
        using var source = LinuxCpuFrequencySource.TryCreate(tree.Options, [0]);
        Assert.NotNull(source);
        tree.Write("sys/devices/system/cpu/cpu0/cpufreq/scaling_cur_freq", "");
        var hertz = new double[1];

        Assert.False(source.TryReadFrequencies(hertz));
        Assert.True(double.IsNaN(hertz[0]));
    }

    [Fact]
    public void Warm_reads_do_not_allocate()
    {
        using var source = LinuxCpuFrequencySource.TryCreate(FixtureTree.Captured("server"), ServerCpus);
        Assert.NotNull(source);
        var hertz = new double[8];

        Assert.Equal(0, Allocations.Measure(() => source.TryReadFrequencies(hertz)));
    }
}
