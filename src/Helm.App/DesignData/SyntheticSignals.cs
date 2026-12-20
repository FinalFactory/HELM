namespace Helm.App.DesignData;

/// <summary>
/// Deterministic synthetic signals for the demo mode and UI tests, ported from the mockup's script
/// (docs/mookup/Main.dc.html) so the demo looks like the design. Every signal is a pure function of the time, measured
/// as an age in seconds before a fixed <see cref="Anchor"/>: at the anchor the values equal the mockup's "now".
/// </summary>
public sealed class SyntheticSignals
{
    public SyntheticSignals(DateTimeOffset anchor) => Anchor = anchor;

    public DateTimeOffset Anchor { get; }

    public const double MemoryTotalBytes = 64.0 * 1024 * 1024 * 1024;
    public const double GpuMemoryTotalBytes = 24.0 * 1024 * 1024 * 1024;

    /// <summary>Age of <paramref name="time"/> relative to the anchor; negative after it.</summary>
    public double AgeOf(DateTimeOffset time) => (Anchor - time).TotalSeconds;

    /// <summary>CPU utilization in percent.</summary>
    public static double Cpu(double t)
    {
        var v = 24 + 10 * Math.Sin(t / 5200 + 0.7)
            + 12 * (Noise(t / 600, 1) - 0.5)
            + 14 * (Noise(t / 45, 2) - 0.5)
            + 10 * (Noise(t / 4, 3) - 0.5)
            + Bump(t, 38, 7, 46)
            + Bump(t, 1500, 160, 30)
            + Bump(t, 15000, 1400, 38)
            + Bump(t, 52000, 3000, 25);
        return Math.Clamp(v, 1, 99);
    }

    /// <summary>Memory used in percent of <see cref="MemoryTotalBytes"/>.</summary>
    public static double MemoryPercent(double t)
    {
        var v = 48 + 6 * Math.Sin(t / 9000 + 2)
            + 5 * (Noise(t / 1800, 5) - 0.5)
            + 1.5 * (Noise(t / 30, 6) - 0.5)
            + Bump(t, 15000, 2500, 9);
        return Math.Clamp(v, 1, 99);
    }

    /// <summary>Download in Mbit/s.</summary>
    public static double NetworkMbit(double t)
    {
        var n = Noise(t / 300, 7);
        var v = 6 + 30 * n * n * n
            + 8 * Noise(t / 5, 8)
            + Bump(t, 38, 10, 60)
            + Bump(t, 3000, 400, 120)
            + Bump(t, 30000, 2000, 80);
        return Math.Clamp(v, 0, 198);
    }

    /// <summary>Upload in Mbit/s.</summary>
    public static double NetworkUploadMbit(double t) => 1.5 + 3 * Noise(t / 7, 13);

    /// <summary>GPU utilization in percent.</summary>
    public static double Gpu(double t) => 18 + 10 * (Noise(t / 6, 11) - 0.5) + Bump(t, 38, 9, 20);

    /// <summary>Disk throughput (read + write) in MB/s.</summary>
    public static double DiskMegabytes(double t) => 10 + 30 * Math.Pow(Noise(t / 4, 12), 3);

    /// <summary>Share of disk throughput that is reads.</summary>
    public static double DiskReadShare(double t) => 0.6 + 0.3 * (Noise(t / 9, 14) - 0.5);

    /// <summary>CPU package temperature in °C.</summary>
    public static double CpuTemperature(double t) => 52 + Cpu(t) * 0.35;

    /// <summary>Average CPU clock in Hz.</summary>
    public static double CpuClock(double t) => (4.3 + 0.012 * Cpu(t)) * 1e9;

    /// <summary>Load of one logical processor in percent, spread around the total like the mockup's heat strip.</summary>
    public static double CoreLoad(double t, int core) =>
        Math.Clamp(Cpu(t) / 100 + (Hash(core + 4242) - 0.45) * 0.9 + 0.1 * (Noise(t / 3, 20 + core) - 0.5), 0.0, 1) * 100;

    /// <summary>Clock of one logical processor in Hz: the average clock plus a per-core offset, capped at 5.7 GHz.</summary>
    public static double CoreClock(double t, int core) =>
        Math.Min(5.7e9, (4.25 + 0.011 * CoreLoad(t, core) + 0.3 * (Hash(core + 777) - 0.5)) * 1e9);

    /// <summary>CPU package power in watts (EMI-like): idle floor plus load.</summary>
    public static double CpuPackagePower(double t) => 38 + 1.35 * Cpu(t);

    /// <summary>Power of one physical core in watts (EMI-like, on demand).</summary>
    public static double PhysicalCorePower(double t, int core) =>
        0.6 + 0.07 * (CoreLoad(t, 2 * core) + CoreLoad(t, 2 * core + 1)) / 2 * (1 + 0.2 * Hash(core + 99));

    /// <summary>A cumulative energy counter in joules that grows with an average power (ages are negative later).</summary>
    public static double Energy(double t, double averageWatts, double offsetJoules) => offsetJoules - averageWatts * t;

    /// <summary>Share of time tasks waited for the CPU, in percent (PSI-like "some").</summary>
    public static double CpuPressure(double t) => 0.3 + 0.08 * Math.Max(0, Cpu(t) - 30) + 0.4 * Noise(t / 11, 40);

    /// <summary>Memory pressure in percent (PSI-like).</summary>
    public static double MemoryPressure(double t, bool full) =>
        (full ? 0.02 : 0.1) + (full ? 0.05 : 0.3) * Math.Pow(Noise(t / 17, full ? 41 : 42), 4);

    /// <summary>I/O pressure in percent (PSI-like "some").</summary>
    public static double IoPressure(double t) => 0.2 + 2.5 * Math.Pow(Noise(t / 6, 43), 3);

    /// <summary>Utilization of the integrated GPU in percent.</summary>
    public static double IntegratedGpu(double t) => 3 + 6 * Noise(t / 8, 31);

    /// <summary>GPU board power in watts.</summary>
    public static double GpuPower(double t) => 32 + 3.1 * Gpu(t);

    /// <summary>GPU temperature in °C.</summary>
    public static double GpuTemperature(double t) => 39 + 0.42 * Gpu(t);

    /// <summary>One engine class of the discrete GPU in percent.</summary>
    public static double GpuEngine(double t, int engine) => engine switch
    {
        0 => Gpu(t),
        1 => 1.5 + 4 * Noise(t / 5, 32),
        2 => 7 + 5 * Noise(t / 9, 33),
        3 => 0,
        _ => 3 * Noise(t / 13, 34),
    };

    /// <summary>Battery charge in percent: slowly discharging.</summary>
    public static double BatteryLevel(double t) => Math.Clamp(78 + t / 900, 5, 100);

    /// <summary>Battery power in watts; negative while it delivers power (discharging).</summary>
    public static double BatteryPower(double t) => -(14 + 4 * Noise(t / 20, 50));

    /// <summary>Full-charge energy of the demo battery in joules (70 Wh).</summary>
    public const double BatteryFullJoules = 70 * 3600;

    /// <summary>Read + write of one disk in MB/s, as a share of the total.</summary>
    public static double DiskShare(int disk) => disk switch { 0 => 0.62, 1 => 0.3, _ => 0.08 };

    /// <summary>The mockup's integer hash, mapped to [0, 1).</summary>
    public static double Hash(int value)
    {
        unchecked
        {
            var n = (uint)value ^ 0x9E3779B9;
            n *= 0x85EBCA6B;
            n ^= n >> 13;
            n *= 0xC2B2AE35;
            n ^= n >> 16;
            return n / 4294967296.0;
        }
    }

    /// <summary>Smooth value noise in [0, 1).</summary>
    public static double Noise(double x, int seed)
    {
        var i = Math.Floor(x);
        var f = x - i;
        var s = f * f * (3 - 2 * f);
        var index = (int)(long)i;
        var a = Hash(unchecked(index + seed * 7919));
        var b = Hash(unchecked(index + 1 + seed * 7919));
        return a + (b - a) * s;
    }

    private static double Bump(double t, double center, double width, double height)
    {
        var d = (t - center) / width;
        return height * Math.Exp(-d * d);
    }
}
