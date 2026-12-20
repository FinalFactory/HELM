namespace Helm.Core.Sensors;

/// <summary>
/// Turns a monotonically increasing counter (bytes, operations, busy time) into a per-second rate.
/// The one place where counter deltas are computed; providers must not hand-roll this.
/// </summary>
/// <remarks>Mutable struct: keep it in a field or array element and never copy it.</remarks>
public struct CounterRate
{
    private ulong _previous;
    private bool _hasPrevious;

    /// <summary>
    /// Records <paramref name="value"/> and returns the rate since the previous value in units per second,
    /// or NaN when no rate can be stated honestly: first sample, counter went backwards (reset or device
    /// replaced), or no time elapsed.
    /// </summary>
    public double Update(ulong value, in SampleContext context) =>
        Update(value, context.IsFirstSample ? TimeSpan.Zero : context.Elapsed, context.IsFirstSample);

    /// <inheritdoc cref="Update(ulong, in SampleContext)"/>
    public double Update(ulong value, TimeSpan elapsed, bool reset = false)
    {
        var hadPrevious = _hasPrevious && !reset;
        var previous = _previous;
        _previous = value;
        _hasPrevious = true;

        if (!hadPrevious || value < previous || elapsed <= TimeSpan.Zero)
        {
            return double.NaN;
        }

        return (value - previous) / elapsed.TotalSeconds;
    }

    public void Reset() => _hasPrevious = false;
}

/// <summary>
/// Extends a counter that the OS reports with fewer than 64 bits (and therefore wraps) to a monotonic
/// 64-bit counter. Assumes at most one wrap between two reads and a step below half the counter range; a larger
/// backwards step is treated as a reset, which <see cref="CounterRate"/> then reports as "no rate".
/// </summary>
/// <remarks>Mutable struct: keep it in a field or array element and never copy it.</remarks>
public struct WrappingCounter
{
    private ulong _extended;
    private ulong _lastRaw;
    private bool _hasLast;

    /// <param name="raw">The raw counter value.</param>
    /// <param name="bits">Width of the raw counter, 1–63.</param>
    public ulong Extend(ulong raw, int bits)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(bits, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(bits, 63);
        var modulus = 1UL << bits;
        raw &= modulus - 1;

        if (!_hasLast)
        {
            _extended = raw;
        }
        else if (raw >= _lastRaw)
        {
            _extended += raw - _lastRaw;
        }
        else if (raw + modulus - _lastRaw < modulus / 2)
        {
            // A wrap: the counter passed its maximum and the implied step is plausible.
            _extended += raw + modulus - _lastRaw;
        }
        else
        {
            // A reset (driver reload, device replaced): restart from the raw value. The extended value goes
            // backwards, so CounterRate reports no rate instead of a jump of almost 2^bits.
            _extended = raw;
        }

        _lastRaw = raw;
        _hasLast = true;
        return _extended;
    }

    /// <summary>
    /// Forgets the history. Call when the source knows the counter restarted (device replaced, driver reloaded):
    /// the half-range heuristic cannot see a reset from a value in the upper half of the range.
    /// </summary>
    public void Reset() => _hasLast = false;
}
