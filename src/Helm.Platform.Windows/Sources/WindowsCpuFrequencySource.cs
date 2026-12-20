using System.Globalization;
using System.Runtime.Versioning;
using Helm.Core.Platform;
using Helm.Platform.Windows.Pdh;

namespace Helm.Platform.Windows.Sources;

/// <summary>
/// Current clock per logical processor, computed like Task Manager's "Speed":
/// <c>Processor Frequency</c> (nominal MHz) x <c>% Processor Performance</c> / 100, from the PDH
/// "Processor Information" object.
/// </summary>
/// <remarks>
/// <para>
/// Why PDH and not <c>CallNtPowerInformation(ProcessorInformation)</c>: on the Ryzen 9 9950X3D test machine
/// (Windows 11 26200) <c>CurrentMhz</c> was 4300 (= MaxMhz, the nominal clock) on every processor, idle and under
/// full load, while the PDH figure ranged from 3.5 to 5.4 GHz per processor and followed the load, as Task Manager
/// does. See <c>WindowsCpuFrequencySourceTests.Pdh_clocks_follow_load_while_power_information_is_logged</c>.
/// </para>
/// <para>
/// "% Processor Performance" is a rate counter: the first read after creation has no value (NaN). Instance names
/// are <c>NUMA node,index in node</c> (see <see cref="ProcessorInstanceMap"/>); PDH does not promise an order, so names
/// are parsed in place on every read (no allocation) instead of caching positions. At creation the names must cover
/// every logical processor exactly once, or the source is not offered: clocks on the wrong processors would be
/// worse than none.
/// </para>
/// </remarks>
[SupportedOSPlatform("windows")]
internal sealed class WindowsCpuFrequencySource : ICpuFrequencySource, IDisposable
{
    private const double HertzPerMegahertz = 1_000_000;

    private readonly ProcessorInstanceMap _instances;
    private readonly PdhQuery _query;
    private readonly PdhCounter _performance;
    private readonly PdhCounter _nominal;
    private readonly double[] _nominalMegahertz;

    private WindowsCpuFrequencySource(ProcessorInstanceMap instances, int logicalProcessorCount, PdhQuery query,
        PdhCounter performance, PdhCounter nominal)
    {
        _instances = instances;
        _query = query;
        _performance = performance;
        _nominal = nominal;
        _nominalMegahertz = new double[logicalProcessorCount];
    }

    /// <summary>Opens the PDH counters, or returns null with a reason when they do not exist.</summary>
    public static WindowsCpuFrequencySource? TryCreate(ProcessorGroups groups, out string? reason)
    {
        ArgumentNullException.ThrowIfNull(groups);
        var instances = ProcessorInstanceMap.Query(groups, out var problem);
        if (instances is null)
        {
            reason = "the NUMA topology could not be mapped: " + problem;
            return null;
        }

        var query = PdhQuery.TryOpen();
        if (query is null)
        {
            reason = "PDH is not available.";
            return null;
        }

        var performance = query.TryAddCounter(@"\Processor Information(*)\% Processor Performance");
        var nominal = query.TryAddCounter(@"\Processor Information(*)\Processor Frequency");
        if (performance is null || nominal is null)
        {
            query.Dispose();
            reason = "The PDH counters '\\Processor Information(*)\\% Processor Performance' and "
                + "'Processor Frequency' do not exist.";
            return null;
        }

        // Prime the rate counter so the first sample after start already has a value. "Processor Frequency" is not a
        // rate, so its instance names are readable after this one collection.
        var mismatch = query.Collect() && nominal.TryGetArray(out var names)
            ? CheckCoverage(names, instances, groups.LogicalProcessorCount)
            : "no instances";
        if (mismatch is not null)
        {
            query.Dispose();
            reason = @"the '\Processor Information(*)' instance names do not match this machine's NUMA topology ("
                + mismatch + ").";
            return null;
        }

        reason = null;
        return new WindowsCpuFrequencySource(instances, groups.LogicalProcessorCount, query, performance, nominal);
    }

    /// <summary>Null when the instance names map to every logical processor exactly once, else what is wrong.</summary>
    private static string? CheckCoverage(PdhArray names, ProcessorInstanceMap instances, int count)
    {
        var seen = new bool[count];
        var mapped = 0;
        for (var i = 0; i < names.Count; i++)
        {
            if (!instances.TryParseInstance(names.GetName(i), out var index))
            {
                continue;
            }

            if (seen[index])
            {
                return string.Create(CultureInfo.InvariantCulture, $"two instances map to logical processor {index}");
            }

            seen[index] = true;
            mapped++;
        }

        return mapped == count
            ? null
            : string.Create(CultureInfo.InvariantCulture, $"{mapped} of {count} logical processors have an instance");
    }

    public bool TryReadFrequencies(Span<double> hertzPerProcessor)
    {
        hertzPerProcessor.Fill(double.NaN);
        if (!_query.Collect())
        {
            return false;
        }

        _nominalMegahertz.AsSpan().Fill(double.NaN);
        if (!_nominal.TryGetArray(out var nominal))
        {
            return false;
        }

        for (var i = 0; i < nominal.Count; i++)
        {
            if (_instances.TryParseInstance(nominal.GetName(i), out var index) && nominal.TryGetValue(i, out var mhz) &&
                mhz > 0)
            {
                _nominalMegahertz[index] = mhz;
            }
        }

        if (!_performance.TryGetArray(out var performance))
        {
            return false;
        }

        var any = false;
        for (var i = 0; i < performance.Count; i++)
        {
            if (_instances.TryParseInstance(performance.GetName(i), out var index) &&
                index < hertzPerProcessor.Length && performance.TryGetValue(i, out var percent) && percent >= 0 &&
                double.IsFinite(_nominalMegahertz[index]))
            {
                hertzPerProcessor[index] = _nominalMegahertz[index] * percent / 100.0 * HertzPerMegahertz;
                any = true;
            }
        }

        return any;
    }

    public void Dispose() => _query.Dispose();
}
