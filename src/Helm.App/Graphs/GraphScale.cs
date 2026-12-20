namespace Helm.App.Graphs;

/// <summary>Value-axis helpers shared by the graph controls.</summary>
public static class GraphScale
{
    /// <summary>
    /// Smallest "nice" number (1, 2, 2.5, 5 × 10ⁿ) at or above <paramref name="value"/>, so an auto-scaled axis ends on
    /// a readable label. Returns 1 for zero, negative or missing values so an empty graph still has an axis.
    /// </summary>
    public static double NiceCeiling(double value)
    {
        if (!double.IsFinite(value) || value <= 0)
        {
            return 1;
        }

        var magnitude = Math.Pow(10, Math.Floor(Math.Log10(value)));
        foreach (var step in (ReadOnlySpan<double>)[1, 2, 2.5, 5, 10])
        {
            var candidate = step * magnitude;
            if (candidate >= value * (1 - 1e-9))
            {
                return candidate;
            }
        }

        return 10 * magnitude;
    }

    /// <summary>
    /// Smallest power of two at or above <paramref name="value"/> (1, 2, 4, … 512, 1024, …), or with
    /// <paramref name="threeHalves"/> also 1.5 × a power of two (…, 16, 24, 32, 48, 64, 96, 128, …). For values shown
    /// in binary units (KiB, MiB, GiB): the top and its half are round in the unit the axis prints ("1 GiB/s" and
    /// "512 MiB/s", "64 GiB" and "32 GiB"), where a decimal ceiling would print "953.7 MiB/s". Returns 1 for zero,
    /// negative, missing or sub-unit values (a byte is the smallest step the formatter prints).
    /// </summary>
    public static double NiceCeilingBinary(double value, bool threeHalves = false)
    {
        if (!double.IsFinite(value) || value <= 1)
        {
            return 1;
        }

        var power = Math.Pow(2, Math.Ceiling(Math.Log2(value * (1 - 1e-9))));
        return threeHalves && power * 0.75 >= value * (1 - 1e-9) ? power * 0.75 : power;
    }

    /// <summary>Maps a value to 0 (bottom) … 1 (top), clamped.</summary>
    public static double Normalize(double value, double minimum, double maximum) =>
        maximum > minimum ? Math.Clamp((value - minimum) / (maximum - minimum), 0, 1) : 0;
}
