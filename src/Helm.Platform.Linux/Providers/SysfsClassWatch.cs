using System.IO.Enumeration;
using Helm.Core.Sensors;

namespace Helm.Platform.Linux.Providers;

/// <summary>Selects the entries of a class directory that a provider cares about (for example <c>cardN</c>).</summary>
internal delegate bool SysfsEntryFilter(ReadOnlySpan<char> name);

/// <summary>
/// Notices devices that appear in or disappear from a sysfs class directory (<c>/sys/class/hwmon</c>,
/// <c>/sys/class/drm</c>, <c>/sys/class/power_supply</c>) by listing it at a throttled cadence and comparing the entry
/// names with the set seen at discovery. Hotplugged hardware (USB coolers and fan hubs, drivers loaded after start,
/// eGPUs, Bluetooth peripherals with batteries) is found this way without a netlink listener thread.
/// </summary>
/// <remarks>
/// <para>
/// A check is one directory listing: names are compared in place, without allocating a string per entry. The listing
/// itself allocates its enumerator (a few hundred bytes) once per <see cref="Interval"/>, which is accepted at that
/// rate; between checks <see cref="IsDue"/> allocates nothing.
/// </para>
/// <para>
/// Take the <see cref="Snapshot"/> before scanning the devices in <c>Discover</c>: a device that appears between the
/// two is then seen by the next check instead of being missed for good.
/// </para>
/// </remarks>
internal sealed class SysfsClassWatch
{
    private static readonly EnumerationOptions Options = new()
    {
        AttributesToSkip = 0,
        IgnoreInaccessible = true,
        RecurseSubdirectories = false,
        ReturnSpecialDirectories = false,
    };

    private readonly string _directory;
    private readonly SysfsEntryFilter? _filter;
    private string[] _known = [];
    private TimeSpan _sinceCheck;

    public SysfsClassWatch(string directory, TimeSpan interval, SysfsEntryFilter? filter = null)
    {
        _directory = directory;
        Interval = interval;
        _filter = filter;
    }

    public TimeSpan Interval { get; }

    /// <summary>Records the entries present now as the known set. Discovery only; allocates.</summary>
    public void Snapshot()
    {
        var names = new List<string>();
        try
        {
            if (Directory.Exists(_directory))
            {
                foreach (var entry in Directory.EnumerateFileSystemEntries(_directory, "*", Options))
                {
                    var name = SysfsLinks.LastSegment(entry);
                    if (_filter is null || _filter(name))
                    {
                        names.Add(name);
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // An unreadable class directory counts as empty; the next check compares against that.
        }

        names.Sort(StringComparer.Ordinal);
        _known = [.. names];
        _sinceCheck = TimeSpan.Zero;
    }

    /// <summary>
    /// Adds the time since the provider's previous sample and returns true once <see cref="Interval"/> has passed
    /// (then the time starts over). Allocation-free.
    /// </summary>
    public bool IsDue(in SampleContext context)
    {
        _sinceCheck += context.Elapsed;
        if (_sinceCheck < Interval)
        {
            return false;
        }

        _sinceCheck = TimeSpan.Zero;
        return true;
    }

    /// <summary>True when the directory's entries differ from the last <see cref="Snapshot"/>.</summary>
    public bool HasChanged()
    {
        try
        {
            if (!Directory.Exists(_directory))
            {
                return _known.Length != 0;
            }

            using var comparer = new Comparer(_directory, _known, _filter);
            while (comparer.MoveNext())
            {
                // Comparer never yields: it counts in ShouldIncludeEntry.
            }

            return comparer.Unknown || comparer.Matched != _known.Length;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Index of <paramref name="name"/> in the ordinally sorted <paramref name="sorted"/>, or -1.</summary>
    private static int Find(string[] sorted, ReadOnlySpan<char> name)
    {
        var low = 0;
        var high = sorted.Length - 1;
        while (low <= high)
        {
            var middle = low + ((high - low) / 2);
            var order = sorted[middle].AsSpan().SequenceCompareTo(name);
            if (order == 0)
            {
                return middle;
            }

            if (order < 0)
            {
                low = middle + 1;
            }
            else
            {
                high = middle - 1;
            }
        }

        return -1;
    }

    private sealed class Comparer(string directory, string[] known, SysfsEntryFilter? filter)
        : FileSystemEnumerator<byte>(directory, Options)
    {
        public int Matched { get; private set; }

        public bool Unknown { get; private set; }

        protected override bool ShouldIncludeEntry(ref FileSystemEntry entry)
        {
            var name = entry.FileName;
            if (filter is null || filter(name))
            {
                if (Find(known, name) >= 0)
                {
                    Matched++;
                }
                else
                {
                    Unknown = true;
                }
            }

            return false;
        }

        protected override byte TransformEntry(ref FileSystemEntry entry) => 0;
    }
}
