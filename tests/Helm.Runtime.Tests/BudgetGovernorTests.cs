using Helm.Runtime.Tests.Fakes;

namespace Helm.Runtime.Tests;

/// <summary>The collector's CPU and memory budget (spec section 10), on a fake clock with fake CPU readings.</summary>
public sealed class BudgetGovernorTests
{
    private const double Budget = 0.1;
    private const int MemoryBudget = 30;
    private static readonly TimeSpan Slow = TimeSpan.FromSeconds(10);

    private readonly FakeTimeProvider _time = new();

    /// <summary>One minute passes, then one check with this CPU reading.</summary>
    private static bool Minute(BudgetGovernor governor, FakeTimeProvider time, double cpu, ulong privateBytes = 10 << 20)
    {
        time.Advance(BudgetGovernor.CheckInterval);
        Assert.True(governor.IsCheckDue);
        return governor.Check(cpu, privateBytes, Budget, MemoryBudget, Slow);
    }

    private BudgetGovernor Background()
    {
        var governor = new BudgetGovernor(_time);
        governor.SetInteractive(false);
        return governor;
    }

    [Fact]
    public void Two_minutes_over_the_budget_in_the_background_double_the_interval_and_say_so()
    {
        var governor = Background();

        Assert.False(Minute(governor, _time, 0.24));
        Assert.Equal(1, governor.Factor);
        Assert.True(Minute(governor, _time, 0.24));

        Assert.Equal(2, governor.Factor);
        Assert.Equal(TimeSpan.FromSeconds(20), governor.BackgroundInterval(Slow));
        Assert.Equal(["Collector over its CPU budget (0.24 % > 0.10 %): background sampling slowed to 20 s."],
            governor.Messages);
    }

    [Fact]
    public void Slightly_over_the_budget_is_tolerated()
    {
        var governor = Background();
        for (var i = 0; i < 10; i++)
        {
            Assert.False(Minute(governor, _time, Budget * 1.15));
        }

        Assert.Equal(1, governor.Factor);
        Assert.Empty(governor.Messages);
    }

    [Fact]
    public void The_interval_doubles_up_to_a_minute()
    {
        var governor = Background();
        for (var i = 0; i < 20; i++)
        {
            Minute(governor, _time, 1.0);
        }

        Assert.Equal(TimeSpan.FromSeconds(60), governor.BackgroundInterval(Slow));
        Assert.Equal(8, governor.Factor);
        Assert.Contains("slowed to 60 s", Assert.Single(governor.Messages), StringComparison.Ordinal);
        // A configured interval above the cap is never shortened.
        Assert.Equal(TimeSpan.FromSeconds(90), governor.BackgroundInterval(TimeSpan.FromSeconds(90)));
    }

    [Fact]
    public void Ten_minutes_well_under_the_budget_step_back_down()
    {
        var governor = Background();
        Minute(governor, _time, 0.3);
        Minute(governor, _time, 0.3);
        Assert.Equal(2, governor.Factor);

        for (var i = 0; i < 9; i++)
        {
            Assert.False(Minute(governor, _time, Budget * 0.5));
        }

        Assert.True(Minute(governor, _time, Budget * 0.5));
        Assert.Equal(1, governor.Factor);
        Assert.Empty(governor.Messages);
    }

    [Fact]
    public void Minutes_with_a_window_open_do_not_count()
    {
        var governor = new BudgetGovernor(_time);
        for (var i = 0; i < 5; i++)
        {
            Assert.False(Minute(governor, _time, 5.0));
        }

        Assert.Equal(1, governor.Factor);

        // Closing the window: the first minute after it still carries the window's CPU in its average.
        governor.SetInteractive(false);
        _time.AdvanceSeconds(30);
        Assert.False(governor.Check(5.0, 0, Budget, MemoryBudget, Slow));
        Assert.False(Minute(governor, _time, 0.24));
        Assert.True(Minute(governor, _time, 0.24));
    }

    [Fact]
    public void Private_memory_over_its_budget_is_reported_without_action()
    {
        var governor = Background();

        Minute(governor, _time, 0.01, privateBytes: 34UL << 20);

        Assert.Equal(["Collector private memory 34.0 MiB is over its budget of 30 MiB."], governor.Messages);
        Assert.Equal(1, governor.Factor);
        Minute(governor, _time, 0.01, privateBytes: 20UL << 20);
        Assert.Empty(governor.Messages);
    }

    [Fact]
    public void An_unknown_cpu_reading_changes_nothing()
    {
        var governor = Background();
        for (var i = 0; i < 5; i++)
        {
            Assert.False(Minute(governor, _time, double.NaN));
        }

        Assert.Equal(1, governor.Factor);
    }
}
