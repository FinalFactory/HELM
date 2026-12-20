using Helm.Core.History;
using Helm.Core.Network;
using Helm.Core.Processes;
using Helm.Core.Sensors;

namespace Helm.App.ViewModels.Network;

/// <summary>
/// Per-app traffic as an <see cref="IHistoryReader"/>, so the shared graph controls (TimeGraph, Sparkline) draw it.
/// The series are fetched from <see cref="INetworkActivity.ReadTraffic"/> off the UI thread at each scan
/// (<see cref="Fetch"/>) and kept here: a graph redraw reads memory, never the session (which may be a collector
/// across IPC). Reads return the stored buckets (fine recent ones, coarse old ones, as the history keeps them) and
/// merge consecutive ones only when a request covers more than its destination holds, keeping minimum, average and
/// maximum. Thread-safe: the set of series is replaced as a whole.
/// </summary>
public sealed class TrafficSeries : IHistoryReader
{
    /// <summary>Points fetched per series at most: a day at the default tiers (720 + 720) fits with room.</summary>
    public const int MaxPoints = 4096;

    // One fetch buffer per background thread (a scan and a detail load may run at once); only the points read are
    // copied out, so a scan of many apps does not allocate a full buffer per series.
    [ThreadStatic]
    private static HistoryPoint[]? t_buffer;

    private Dictionary<SensorId, HistoryPoint[]> _series = [];

    /// <param name="sensorTiers">
    /// The sensor history's tiers. The activity history keeps the process history's layout derived from them
    /// (<see cref="ProcessHistoryOptions.TiersFor(IReadOnlyList{HistoryTier})"/>), so graphs plan with the same buckets.
    /// </param>
    public TrafficSeries(IReadOnlyList<HistoryTier> sensorTiers)
    {
        ArgumentNullException.ThrowIfNull(sensorTiers);
        Tiers = ProcessHistoryOptions.TiersFor(sensorTiers);
    }

    public IReadOnlyList<HistoryTier> Tiers { get; }

    /// <summary>Resolution of the finest tier: what a fetch asks for, so recent data is as fine as it is stored.</summary>
    public TimeSpan Finest => Tiers[0].Resolution;

    /// <summary>The id a graph binds to for one app and direction.</summary>
    public static SensorId SensorFor(string appKey, TrafficDirection direction)
    {
        ArgumentException.ThrowIfNullOrEmpty(appKey);
        return new SensorId((direction == TrafficDirection.Receive ? "net-activity/rx/" : "net-activity/tx/") + appKey);
    }

    /// <summary>
    /// Reads one app's traffic from the activity history (call off the UI thread). Asks for the finest resolution,
    /// so the history mixes tiers: fine recent buckets, coarse old ones.
    /// </summary>
    public HistoryPoint[] Fetch(INetworkActivity activity, string appKey, TrafficDirection direction,
        DateTimeOffset oldest, DateTimeOffset newest)
    {
        ArgumentNullException.ThrowIfNull(activity);
        var buffer = t_buffer ??= new HistoryPoint[MaxPoints];
        var count = activity.ReadTraffic(appKey, direction, oldest, newest, Finest, buffer);
        return buffer.AsSpan(0, Math.Clamp(count, 0, MaxPoints)).ToArray();
    }

    /// <summary>Replaces all series (the result of one scan).</summary>
    public void Set(Dictionary<SensorId, HistoryPoint[]> series)
    {
        ArgumentNullException.ThrowIfNull(series);
        Volatile.Write(ref _series, series);
    }

    /// <summary>Adds or replaces some series, keeping the others.</summary>
    public void Merge(IReadOnlyDictionary<SensorId, HistoryPoint[]> series)
    {
        ArgumentNullException.ThrowIfNull(series);
        var next = new Dictionary<SensorId, HistoryPoint[]>(Volatile.Read(ref _series));
        foreach (var (id, points) in series)
        {
            next[id] = points;
        }

        Volatile.Write(ref _series, next);
    }

    public bool Contains(SensorId sensor) => Volatile.Read(ref _series).ContainsKey(sensor);

    public (DateTimeOffset Oldest, DateTimeOffset Newest)? GetRange(SensorId sensor) =>
        Volatile.Read(ref _series).TryGetValue(sensor, out var points) && points.Length > 0
            ? (points[0].Time, points[^1].Time)
            : null;

    public int Read(SensorId sensor, DateTimeOffset oldest, DateTimeOffset newest, TimeSpan resolution,
        Span<HistoryPoint> destination)
    {
        if (destination.IsEmpty || newest < oldest ||
            !Volatile.Read(ref _series).TryGetValue(sensor, out var points) || points.Length == 0)
        {
            return 0;
        }

        // Points overlapping [oldest, newest]: a point covers its time up to the next point's (or one finest step).
        var first = FirstEndingAfter(points, oldest);
        var end = first;
        while (end < points.Length && points[end].Time <= newest)
        {
            end++;
        }

        var available = end - first;
        if (available <= 0)
        {
            return 0;
        }

        // The stored buckets as they are (the series already follows the history's tiers); merged in groups only when
        // there are more than the destination holds.
        var group = Math.Max(1, (available + destination.Length - 1) / destination.Length);
        var written = 0;
        for (var i = first; i < end && written < destination.Length; i += group)
        {
            destination[written++] = Merge(points.AsSpan(i, Math.Min(group, end - i)));
        }

        return written;
    }

    private int FirstEndingAfter(HistoryPoint[] points, DateTimeOffset oldest)
    {
        int low = 0, high = points.Length;
        while (low < high)
        {
            var middle = (low + high) / 2;
            var ends = middle + 1 < points.Length ? points[middle + 1].Time : points[middle].Time + Finest;
            if (ends <= oldest)
            {
                low = middle + 1;
            }
            else
            {
                high = middle;
            }
        }

        return low;
    }

    private static HistoryPoint Merge(ReadOnlySpan<HistoryPoint> points)
    {
        if (points.Length == 1)
        {
            return points[0];
        }

        double min = double.PositiveInfinity, max = double.NegativeInfinity, sum = 0;
        var samples = 0;
        foreach (var point in points)
        {
            if (point.IsGap)
            {
                continue;
            }

            min = Math.Min(min, double.IsNaN(point.Min) ? point.Average : point.Min);
            max = Math.Max(max, double.IsNaN(point.Max) ? point.Average : point.Max);
            sum += point.Average;
            samples++;
        }

        return samples == 0
            ? new HistoryPoint(points[0].Time, double.NaN, double.NaN, double.NaN)
            : new HistoryPoint(points[0].Time, min, sum / samples, max);
    }
}
