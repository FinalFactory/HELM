using Helm.App.Formatting;
using Helm.Runtime.Settings;

namespace Helm.App.ViewModels.Processes;

/// <summary>
/// A value-threshold milestone attached to a top-level row of a sorted process list (for example "75%", "50%", "25%",
/// "10%", "5%" for CPU, or "4 GiB", "1 GiB", "256 MiB" for memory). Stored as a small value with a pre-allocated label
/// string so rebuilds allocate nothing per row; tooltips are formatted on demand when hovered.
/// </summary>
public readonly record struct ProcessMilestone(string? Label, int Band, bool IsTop)
{
    public static ProcessMilestone None => default;

    /// <summary>Whether a boundary tick and label are drawn at the top of this row.</summary>
    public bool HasLabel => Label is not null;
}

/// <summary>
/// Value-threshold ladders for numeric process columns. Marks where rows in a sorted list cross round magnitude
/// boundaries (descending: above the line is ≥ threshold, below is &lt; threshold; ascending: above is &lt; threshold,
/// below is ≥ threshold).
/// </summary>
public static class ProcessMilestones
{
    private const double KiB = 1024;
    private const double MiB = KiB * 1024;
    private const double GiB = MiB * 1024;
    private const double TiB = GiB * 1024;

    private readonly record struct Step(double Value, string Label);

    private sealed class Ladder(Step[] steps, string lowLabel, string highLabel, bool capAtTop = false)
    {
        public Step[] Steps { get; } = steps;
        public string LowLabel { get; } = lowLabel;
        public string HighLabel { get; } = highLabel;
        public bool CapAtTop { get; } = capAtTop;

        public int BandOf(double value)
        {
            if (!double.IsFinite(value))
            {
                return -1;
            }

            var steps = Steps;
            var band = 0;
            while (band < steps.Length && value >= steps[band].Value)
            {
                band++;
            }

            if (CapAtTop && band == steps.Length && value <= steps[^1].Value)
            {
                return steps.Length - 1;
            }

            return band;
        }

        public string LabelFor(int band, bool descending, bool isTop)
        {
            if (band < 0)
            {
                return Core.Sensors.SensorFormatter.NotAvailable;
            }

            if (descending)
            {
                if (band == 0)
                {
                    return isTop ? LowLabel : Steps[0].Label;
                }

                return band < Steps.Length ? Steps[band].Label : HighLabel;
            }

            return band == 0 ? LowLabel : Steps[band - 1].Label;
        }

        public string FormatBand(int band)
        {
            if (band < 0)
            {
                return "unavailable";
            }

            if (band == 0)
            {
                return "below " + Steps[0].Label;
            }

            if (band >= Steps.Length)
            {
                return Steps[^1].Label + " and above";
            }

            return Steps[band - 1].Label + " – " + Steps[band].Label;
        }
    }

    private static readonly Ladder PercentLadder = new(
        [
            new(0.1, "0.1%"), new(0.5, "0.5%"), new(1, "1%"), new(5, "5%"), new(10, "10%"),
            new(25, "25%"), new(50, "50%"), new(75, "75%"), new(100, "100%"),
        ],
        "<0.1%", ">100%", capAtTop: true);

    private static readonly Ladder BytesLadder = new(
        [
            new(KiB, "1 KiB"), new(64 * KiB, "64 KiB"), new(256 * KiB, "256 KiB"),
            new(MiB, "1 MiB"), new(4 * MiB, "4 MiB"), new(16 * MiB, "16 MiB"),
            new(64 * MiB, "64 MiB"), new(256 * MiB, "256 MiB"), new(512 * MiB, "512 MiB"),
            new(GiB, "1 GiB"), new(2 * GiB, "2 GiB"), new(4 * GiB, "4 GiB"),
            new(8 * GiB, "8 GiB"), new(16 * GiB, "16 GiB"), new(32 * GiB, "32 GiB"),
            new(64 * GiB, "64 GiB"), new(128 * GiB, "128 GiB"), new(256 * GiB, "256 GiB"),
            new(512 * GiB, "512 GiB"), new(TiB, "1 TiB"),
        ],
        "<1 KiB", ">1 TiB");

    private static readonly Ladder ByteRateLadder = new(
        [
            new(KiB, "1 K/s"), new(16 * KiB, "16 K/s"), new(64 * KiB, "64 K/s"), new(256 * KiB, "256 K/s"),
            new(MiB, "1 M/s"), new(4 * MiB, "4 M/s"), new(16 * MiB, "16 M/s"), new(64 * MiB, "64 M/s"),
            new(256 * MiB, "256 M/s"), new(GiB, "1 G/s"), new(4 * GiB, "4 G/s"), new(16 * GiB, "16 G/s"),
        ],
        "<1 K/s", ">16 G/s");

    // Stored in bytes/s; thresholds correspond to round decimal bit/s values (1 kbit/s = 125 B/s).
    private static readonly Ladder NetworkBitsLadder = new(
        [
            new(125, "1 kb/s"), new(1_250, "10 kb/s"), new(12_500, "100 kb/s"),
            new(125_000, "1 Mb/s"), new(1_250_000, "10 Mb/s"), new(12_500_000, "100 Mb/s"),
            new(125_000_000, "1 Gb/s"), new(1_250_000_000, "10 Gb/s"),
        ],
        "<1 kb/s", ">10 Gb/s");

    private static readonly Ladder CountLadder = new(
        [
            new(1, "1"), new(5, "5"), new(10, "10"), new(25, "25"), new(50, "50"), new(100, "100"),
            new(250, "250"), new(500, "500"), new(1_000, "1k"), new(5_000, "5k"), new(10_000, "10k"),
            new(50_000, "50k"), new(100_000, "100k"), new(1_000_000, "1M"), new(10_000_000, "10M"),
            new(100_000_000, "100M"), new(1_000_000_000, "1G"),
        ],
        "0", ">1G");

    private static readonly Ladder PerSecondLadder = new(
        [
            new(1, "1/s"), new(10, "10/s"), new(50, "50/s"), new(100, "100/s"), new(500, "500/s"),
            new(1_000, "1k/s"), new(10_000, "10k/s"), new(100_000, "100k/s"), new(1_000_000, "1M/s"),
        ],
        "<1/s", ">1M/s");

    private static readonly Ladder WattLadder = new(
        [
            new(0.1, "0.1 W"), new(0.5, "0.5 W"), new(1, "1 W"), new(5, "5 W"), new(10, "10 W"),
            new(25, "25 W"), new(50, "50 W"), new(100, "100 W"), new(250, "250 W"), new(500, "500 W"),
        ],
        "<0.1 W", ">500 W");

    private static readonly Ladder DurationLadder = new(
        [
            new(10, "10 s"), new(60, "1 m"), new(600, "10 m"), new(3_600, "1 h"),
            new(21_600, "6 h"), new(86_400, "1 d"), new(604_800, "7 d"), new(2_592_000, "30 d"),
            new(31_536_000, "1 y"),
        ],
        "<10 s", ">1 y");

    private static readonly Ladder SignedBytesLadder = new(
        [
            new(-100 * MiB, "−100 M"), new(-10 * MiB, "−10 M"), new(-MiB, "−1 M"), new(-64 * KiB, "−64 K"),
            new(0, "0"),
            new(64 * KiB, "+64 K"), new(MiB, "+1 M"), new(10 * MiB, "+10 M"), new(100 * MiB, "+100 M"),
        ],
        "<−100 M", ">+100 M");

    // Stored in bytes/s; thresholds correspond to bytes per minute (divided by 60).
    private static readonly Ladder TrendLadder = new(
        [
            new(-10 * MiB / 60, "−10 M/m"), new(-MiB / 60, "−1 M/m"), new(-64 * KiB / 60, "−64 K/m"),
            new(0, "0"),
            new(64 * KiB / 60, "+64 K/m"), new(MiB / 60, "+1 M/m"), new(10 * MiB / 60, "+10 M/m"),
        ],
        "<−10 M/m", ">+10 M/m");

    /// <summary>Whether sorting by <paramref name="column"/> produces value-threshold milestones.</summary>
    public static bool Supports(ProcessColumn column) => LadderFor(column, NetworkUnit.BitsPerSecond) is not null;

    /// <summary>The band index of <paramref name="value"/> in <paramref name="column"/> (-1 for NaN/unsupported).</summary>
    public static int BandOf(ProcessColumn column, double value, NetworkUnit networkUnit) =>
        LadderFor(column, networkUnit)?.BandOf(value) ?? -1;

    /// <summary>
    /// Computes the milestone marker for a top-level row given its <paramref name="band"/> and the previous top-level
    /// row's band (<paramref name="previousBand"/>, or <see cref="int.MinValue"/> for the first row).
    /// </summary>
    public static ProcessMilestone MarkerFor(ProcessColumn column, NetworkUnit networkUnit, bool descending,
        int band, int previousBand)
    {
        var ladder = LadderFor(column, networkUnit);
        if (ladder is null)
        {
            return ProcessMilestone.None;
        }

        var isTop = previousBand == int.MinValue;
        if (!isTop && band == previousBand)
        {
            return ProcessMilestone.None;
        }

        return new ProcessMilestone(ladder.LabelFor(band, descending, isTop), band, isTop);
    }

    /// <summary>Tooltip describing the band of a milestone tick; null when the row has no milestone.</summary>
    public static string? FormatToolTip(ProcessColumn column, NetworkUnit networkUnit, in ProcessMilestone milestone)
    {
        if (!milestone.HasLabel || LadderFor(column, networkUnit) is not { } ladder)
        {
            return null;
        }

        return ProcessColumns.DisplayName(column) + ": " + ladder.FormatBand(milestone.Band);
    }

    private static Ladder? LadderFor(ProcessColumn column, NetworkUnit networkUnit) =>
        ProcessColumns.Spec(column).Format switch
        {
            ProcessCellFormat.Percent => PercentLadder,
            ProcessCellFormat.Bytes => BytesLadder,
            ProcessCellFormat.ByteRate => ByteRateLadder,
            ProcessCellFormat.NetworkRate => networkUnit == NetworkUnit.BytesPerSecond
                ? ByteRateLadder
                : NetworkBitsLadder,
            ProcessCellFormat.Count => CountLadder,
            ProcessCellFormat.PerSecond => PerSecondLadder,
            ProcessCellFormat.Watt => WattLadder,
            ProcessCellFormat.Duration or ProcessCellFormat.Elapsed => DurationLadder,
            ProcessCellFormat.SignedBytes => SignedBytesLadder,
            ProcessCellFormat.Trend => TrendLadder,
            _ => null,
        };
}
