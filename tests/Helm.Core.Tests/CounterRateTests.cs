using Helm.Core.Sensors;

namespace Helm.Core.Tests;

public sealed class CounterRateTests
{
    [Fact]
    public void First_value_only_primes()
    {
        var rate = new CounterRate();

        Assert.True(double.IsNaN(rate.Update(1_000, TimeSpan.FromSeconds(1))));
        Assert.Equal(500, rate.Update(1_500, TimeSpan.FromSeconds(1)));
    }

    [Fact]
    public void Rate_is_delta_per_second()
    {
        var rate = new CounterRate();
        rate.Update(10_000, TimeSpan.Zero);

        Assert.Equal(2_000, rate.Update(15_000, TimeSpan.FromSeconds(2.5)));
        Assert.Equal(0, rate.Update(15_000, TimeSpan.FromSeconds(1)));
        Assert.Equal(1e9, rate.Update(15_000 + 500_000_000, TimeSpan.FromMilliseconds(500)));
    }

    [Fact]
    public void Counter_decrease_is_NaN_and_the_next_rate_uses_the_new_base()
    {
        var rate = new CounterRate();
        rate.Update(1_000, TimeSpan.Zero);

        Assert.True(double.IsNaN(rate.Update(100, TimeSpan.FromSeconds(1))));
        Assert.Equal(50, rate.Update(150, TimeSpan.FromSeconds(1)));
    }

    [Fact]
    public void Zero_or_negative_elapsed_time_is_NaN()
    {
        var rate = new CounterRate();
        rate.Update(1_000, TimeSpan.Zero);

        Assert.True(double.IsNaN(rate.Update(2_000, TimeSpan.Zero)));
        Assert.True(double.IsNaN(rate.Update(3_000, TimeSpan.FromSeconds(-1))));
        Assert.Equal(1_000, rate.Update(4_000, TimeSpan.FromSeconds(1)));
    }

    [Fact]
    public void Reset_and_reset_flag_discard_the_previous_value()
    {
        var rate = new CounterRate();
        rate.Update(1_000, TimeSpan.Zero);
        rate.Reset();
        Assert.True(double.IsNaN(rate.Update(2_000, TimeSpan.FromSeconds(1))));

        Assert.True(double.IsNaN(rate.Update(3_000, TimeSpan.FromSeconds(1), reset: true)));
        Assert.Equal(1_000, rate.Update(4_000, TimeSpan.FromSeconds(1)));
    }

    [Fact]
    public void Context_overload_resets_on_first_sample_and_uses_elapsed_otherwise()
    {
        var rate = new CounterRate();

        Assert.True(double.IsNaN(rate.Update(100, SampleContext.Create(0, TimeSpan.Zero, true))));
        Assert.Equal(100, rate.Update(300, SampleContext.Create(0, TimeSpan.FromSeconds(2), false)));

        // A first sample (after failure or idle) discards state even with a non-zero elapsed time.
        Assert.True(double.IsNaN(rate.Update(10_000, SampleContext.Create(0, TimeSpan.FromSeconds(5), true))));
        Assert.Equal(10, rate.Update(10_010, SampleContext.Create(0, TimeSpan.FromSeconds(1), false)));
    }

    [Fact]
    public void Full_ulong_range_does_not_overflow()
    {
        var rate = new CounterRate();
        rate.Update(0, TimeSpan.Zero);

        Assert.Equal(ulong.MaxValue, rate.Update(ulong.MaxValue, TimeSpan.FromSeconds(1)));
    }
}

public sealed class WrappingCounterTests
{
    [Fact]
    public void First_value_is_returned_as_is()
    {
        var counter = new WrappingCounter();

        Assert.Equal(123UL, counter.Extend(123, 32));
    }

    [Fact]
    public void Thirty_two_bit_wrap_is_extended()
    {
        var counter = new WrappingCounter();

        Assert.Equal(0xFFFF_FFF0UL, counter.Extend(0xFFFF_FFF0, 32));
        Assert.Equal(0x1_0000_0010UL, counter.Extend(0x10, 32));
        Assert.Equal(0x1_0000_0020UL, counter.Extend(0x20, 32));
    }

    [Fact]
    public void Multiple_wraps_across_reads_accumulate()
    {
        var counter = new WrappingCounter();
        const ulong Modulus = 1UL << 32;
        ulong expected = 0;
        ulong raw = 0;
        counter.Extend(raw, 32);

        // Steps of 3/8 of the range: plausible (below half the range), and they wrap on every second or third read.
        for (var i = 0; i < 40; i++)
        {
            const ulong Step = Modulus / 8 * 3;
            expected += Step;
            raw = (raw + Step) % Modulus;
            Assert.Equal(expected, counter.Extend(raw, 32));
        }

        Assert.True(expected > 10 * Modulus);
    }

    [Fact]
    public void Backwards_step_of_half_the_range_or_more_is_a_reset_not_a_wrap()
    {
        var counter = new WrappingCounter();
        var rate = new CounterRate();
        rate.Update(counter.Extend(1_000_000, 32), TimeSpan.Zero);
        rate.Update(counter.Extend(1_000_100, 32), TimeSpan.FromSeconds(1));

        // Driver reload or device swap: the counter restarts near zero. A wrap would invent a ~4.29e9/s spike.
        var afterReset = counter.Extend(50, 32);
        Assert.Equal(50UL, afterReset);
        Assert.True(double.IsNaN(rate.Update(afterReset, TimeSpan.FromSeconds(1))));

        // Counting continues from the new base.
        Assert.Equal(150UL, counter.Extend(150, 32));
        Assert.Equal(100, rate.Update(150, TimeSpan.FromSeconds(1)));
    }

    [Fact]
    public void Wrap_near_the_top_of_the_range_is_still_a_valid_delta()
    {
        var counter = new WrappingCounter();
        var rate = new CounterRate();
        rate.Update(counter.Extend(0xFFFF_FF00, 32), TimeSpan.Zero);

        var extended = counter.Extend(0x10, 32);

        Assert.Equal(0x1_0000_0010UL, extended);
        Assert.Equal(0x110, rate.Update(extended, TimeSpan.FromSeconds(1)));
    }

    [Theory]
    [InlineData(200UL, 71UL, true)] // implied step 127 < 128: wrap
    [InlineData(200UL, 72UL, false)] // implied step 128 = half the 8-bit range: reset
    [InlineData(255UL, 0UL, true)]
    [InlineData(100UL, 99UL, false)] // one step backwards is a reset, never an almost-full wrap
    public void Half_the_range_is_the_boundary_between_wrap_and_reset(ulong last, ulong raw, bool isWrap)
    {
        var counter = new WrappingCounter();
        counter.Extend(last, 8);

        var extended = counter.Extend(raw, 8);

        Assert.Equal(isWrap ? last + (raw + 256 - last) : raw, extended);
    }

    [Fact]
    public void Bits_above_the_width_are_ignored()
    {
        var counter = new WrappingCounter();

        Assert.Equal(0xFFUL, counter.Extend(0x1234_00FF, 8));
        Assert.Equal(0x101UL, counter.Extend(0xFF01, 8));
    }

    [Fact]
    public void Equal_values_mean_no_wrap()
    {
        var counter = new WrappingCounter();
        counter.Extend(500, 16);

        Assert.Equal(500UL, counter.Extend(500, 16));
    }

    [Fact]
    public void Sixty_three_bit_counter_wraps()
    {
        var counter = new WrappingCounter();
        const ulong Max = (1UL << 63) - 1;

        Assert.Equal(Max, counter.Extend(Max, 63));
        Assert.Equal(Max + 2, counter.Extend(1, 63));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(64)]
    public void Bits_outside_one_to_sixty_three_are_rejected(int bits)
    {
        var counter = new WrappingCounter();

        Assert.Throws<ArgumentOutOfRangeException>(() => counter.Extend(1, bits));
    }

    [Fact]
    public void Wrapping_counter_feeds_counter_rate()
    {
        var counter = new WrappingCounter();
        var rate = new CounterRate();
        rate.Update(counter.Extend(0xFFFF_FF00, 32), TimeSpan.Zero);

        Assert.Equal(0x200, rate.Update(counter.Extend(0x100, 32), TimeSpan.FromSeconds(1)));
    }
}
