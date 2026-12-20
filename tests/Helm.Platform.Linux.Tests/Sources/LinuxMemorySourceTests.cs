using Helm.Core.Platform;
using Helm.Platform.Linux.Sources;

namespace Helm.Platform.Linux.Tests.Sources;

public sealed class LinuxMemorySourceTests
{
    private const ulong KiB = 1024;

    private const MemoryFields AllButUsed = MemoryFields.Total | MemoryFields.Available | MemoryFields.Cached |
        MemoryFields.SwapTotal | MemoryFields.SwapUsed | MemoryFields.CommitTotal | MemoryFields.CommitLimit;

    [Fact]
    public void Captured_wsl_meminfo_is_converted_to_bytes()
    {
        using var source = LinuxMemorySource.TryCreate(FixtureTree.Captured("wsl"));

        Assert.NotNull(source);
        // Used is derived by the core from total and available.
        Assert.Equal(AllButUsed, source.SupportedFields);
        Assert.True(source.TryRead(out var reading));
        Assert.Equal(64626352 * KiB, reading.Total);
        Assert.Equal(62801380 * KiB, reading.Available);
        Assert.Equal(0UL, reading.Used);
        Assert.Equal((1438788 + 161000 + 84244) * KiB, reading.Cached); // Cached + Buffers + SReclaimable
        Assert.Equal(16777216 * KiB, reading.SwapTotal);
        Assert.Equal(0UL, reading.SwapUsed);
        Assert.Equal(3434892 * KiB, reading.CommitTotal);
        Assert.Equal(49090392 * KiB, reading.CommitLimit);
    }

    [Fact]
    public void Swap_used_is_total_minus_free()
    {
        using var source = LinuxMemorySource.TryCreate(FixtureTree.Captured("server"));

        Assert.NotNull(source);
        Assert.True(source.TryRead(out var reading));
        Assert.Equal(32768000 * KiB, reading.Total);
        Assert.Equal(20000000 * KiB, reading.Available);
        Assert.Equal((5000000 + 100000 + 300000) * KiB, reading.Cached);
        Assert.Equal(8000000 * KiB, reading.SwapTotal);
        Assert.Equal(2000000 * KiB, reading.SwapUsed);
        Assert.Equal(12345678 * KiB, reading.CommitTotal);
        Assert.Equal(24384000 * KiB, reading.CommitLimit);
    }

    [Fact]
    public void Missing_MemAvailable_leaves_available_unsupported_instead_of_estimating_it()
    {
        // Kernels before 3.14.
        using var tree = FixtureTree.Empty().Write("proc/meminfo", """
            MemTotal:        2048000 kB
            MemFree:          512000 kB
            Buffers:           10000 kB
            Cached:           300000 kB
            SwapTotal:             0 kB
            SwapFree:              0 kB
            """);

        using var source = LinuxMemorySource.TryCreate(tree.Options);

        Assert.NotNull(source);
        Assert.Equal(MemoryFields.Total | MemoryFields.Cached | MemoryFields.SwapTotal | MemoryFields.SwapUsed,
            source.SupportedFields);
        Assert.True(source.TryRead(out var reading));
        Assert.Equal(0UL, reading.Available);
        Assert.Equal(310000 * KiB, reading.Cached); // No SReclaimable on this kernel.
    }

    [Fact]
    public void Meminfo_without_MemTotal_yields_no_source()
    {
        using var tree = FixtureTree.Empty().Write("proc/meminfo", "MemFree: 1 kB\n");
        Assert.Null(LinuxMemorySource.TryCreate(tree.Options));
    }

    [Fact]
    public void A_key_that_disappears_fails_the_read_instead_of_reporting_zero()
    {
        using var tree = FixtureTree.CopyOf("server");
        using var source = LinuxMemorySource.TryCreate(tree.Options);
        Assert.NotNull(source);
        tree.Write("proc/meminfo", "MemTotal:       32768000 kB\nMemFree:  1 kB\n");

        Assert.False(source.TryRead(out _));
    }

    [Fact]
    public void Similar_keys_are_not_confused()
    {
        // "Cached" must not match "SwapCached", and the swap keys must not match each other.
        using var tree = FixtureTree.Empty().Write("proc/meminfo", """
            MemTotal:       1000 kB
            SwapCached:      999 kB
            Cached:           10 kB
            SwapTotal:       100 kB
            SwapFree:         40 kB
            """);

        using var source = LinuxMemorySource.TryCreate(tree.Options);

        Assert.NotNull(source);
        Assert.True(source.TryRead(out var reading));
        Assert.Equal(10 * KiB, reading.Cached);
        Assert.Equal(60 * KiB, reading.SwapUsed);
    }

    [Fact]
    public void Warm_reads_do_not_allocate()
    {
        using var source = LinuxMemorySource.TryCreate(FixtureTree.Captured("wsl"));
        Assert.NotNull(source);

        Assert.Equal(0, Allocations.Measure(() => source.TryRead(out _)));
    }
}
