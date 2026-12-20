using Helm.Runtime.Tests.Fakes;

namespace Helm.Runtime.Tests;

public sealed class SelfAccountingTests
{
    private readonly FakeTimeProvider _time = new();
    private TimeSpan _cpu = TimeSpan.FromSeconds(10);
    private int _memoryReads;

    private SelfAccounting Create() => new(_time, () => _cpu, () =>
    {
        _memoryReads++;
        return ((ulong)_memoryReads * 1000, (ulong)_memoryReads * 2000);
    });

    [Fact]
    public void Cpu_is_the_average_since_start_while_younger_than_a_minute()
    {
        using var self = Create();

        _time.AdvanceSeconds(10);
        _cpu += TimeSpan.FromMilliseconds(100);

        Assert.Equal(1.0, self.CpuPercentOfOneCore(), 6);
    }

    [Fact]
    public void Cpu_covers_about_the_last_minute()
    {
        using var self = Create();
        // A busy first minute: 30 s of CPU in 60 s.
        for (var i = 0; i < 12; i++)
        {
            _time.AdvanceSeconds(5);
            _cpu += TimeSpan.FromSeconds(2.5);
            self.Record();
        }

        // Then two quiet minutes at 1 %.
        for (var i = 0; i < 24; i++)
        {
            _time.AdvanceSeconds(5);
            _cpu += TimeSpan.FromMilliseconds(50);
            self.Record();
        }

        Assert.Equal(1.0, self.CpuPercentOfOneCore(), 6);
    }

    [Fact]
    public void Record_keeps_points_at_least_five_seconds_apart()
    {
        using var self = Create();
        for (var i = 0; i < 100; i++)
        {
            _time.AdvanceSeconds(0.5);
            _cpu += TimeSpan.FromMilliseconds(5);
            self.Record();
        }

        // 50 s at 1 %; frequent recording must not shrink the window to the last few points.
        Assert.Equal(1.0, self.CpuPercentOfOneCore(), 6);
    }

    [Fact]
    public void Cpu_is_unknown_without_elapsed_time()
    {
        using var self = Create();

        Assert.True(double.IsNaN(self.CpuPercentOfOneCore()));
    }

    [Fact]
    public void Memory_is_read_at_most_every_ten_seconds()
    {
        using var self = Create();

        var first = self.Memory();
        _time.AdvanceSeconds(9);
        var cached = self.Memory();
        _time.AdvanceSeconds(1);
        var fresh = self.Memory();

        Assert.Equal((1000UL, 2000UL), first);
        Assert.Equal(first, cached);
        Assert.Equal((2000UL, 4000UL), fresh);
        Assert.Equal(2, _memoryReads);
    }

    [Fact]
    public void The_real_process_reports_memory_and_cpu()
    {
        using var self = new SelfAccounting();
        var spinUntil = Environment.TickCount64 + 200;
        while (Environment.TickCount64 < spinUntil)
        {
            Thread.SpinWait(1000);
        }

        var (privateBytes, workingSet) = self.Memory();
        var cpu = self.CpuPercentOfOneCore();

        Assert.True(privateBytes > 1UL << 20, $"private bytes {privateBytes}");
        Assert.True(workingSet > 1UL << 20, $"working set {workingSet}");
        Assert.True(cpu > 0, $"cpu {cpu}");
    }

    [Fact]
    public void Record_allocates_nothing()
    {
        using var self = new SelfAccounting();
        self.Record();

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 1000; i++)
        {
            self.Record();
        }

        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }
}
