using System.Diagnostics;
using System.Globalization;
using System.Text;
using Avalonia.Threading;

namespace Helm.App.Diagnostics;

/// <summary>
/// Developer diagnostic for the UI's own cost (spec section 9 budgets): when the <see cref="Variable"/> environment
/// variable names a file, appends one line every <see cref="Interval"/> with the process CPU (% of one core), working
/// set, managed heap and allocation rate (all threads and the UI thread), GC counts, and calls, time and allocation of
/// the UI work counted by <see cref="PerfCounters"/>. Runs on its own timer thread; off (and free) when the variable is
/// not set. Costs well under 0.1 % of a core while on.
/// </summary>
internal sealed class PerfLog : IDisposable
{
    public const string Variable = "HELM_PERF_LOG";

    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(5);

    private readonly string _path;
    private readonly Timer _timer;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly long[] _calls = new long[Enum.GetValues<PerfCounter>().Length];
    private readonly double[] _milliseconds = new double[Enum.GetValues<PerfCounter>().Length];
    private readonly long[] _bytes = new long[Enum.GetValues<PerfCounter>().Length];
    private long _lastUiAllocated;
    private TimeSpan _lastCpu;
    private long _lastAllocated;
    private double _lastSeconds;

    private PerfLog(string path)
    {
        _path = path;
        _lastCpu = Environment.CpuUsage.TotalTime;
        _lastAllocated = GC.GetTotalAllocatedBytes();
        File.AppendAllText(path, string.Create(CultureInfo.InvariantCulture,
            $"# HELM perf log, pid {Environment.ProcessId}, started {DateTime.Now:yyyy-MM-dd HH:mm:ss}, interval {Interval.TotalSeconds:F0} s{Environment.NewLine}"));
        _timer = new Timer(_ => Write(), null, Interval, Interval);
    }

    /// <summary>Starts the log when <paramref name="path"/> is set; null otherwise.</summary>
    public static PerfLog? Start(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        PerfCounters.Enabled = true;
        return new PerfLog(path);
    }

    public void Dispose()
    {
        _timer.Dispose();
        Write();
    }

    private void Write()
    {
        try
        {
            lock (_timer)
            {
                File.AppendAllText(_path, Line());
            }
        }
        catch (IOException)
        {
            // A diagnostic must never take the app down; a locked or full disk only loses lines.
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private string Line()
    {
        var seconds = _clock.Elapsed.TotalSeconds;
        var span = Math.Max(0.001, seconds - _lastSeconds);
        var cpu = Environment.CpuUsage.TotalTime;
        var allocated = GC.GetTotalAllocatedBytes();
        var info = GC.GetGCMemoryInfo();
        var uiAllocated = UiThreadAllocated();

        var line = new StringBuilder();
        line.Append(CultureInfo.InvariantCulture,
            $"t={seconds:F0}s cpu={(cpu - _lastCpu).TotalMilliseconds / (span * 10):F2}% " +
            // Working set only: Process.PrivateMemorySize64 snapshots every process on the machine (tens of ms on
            // Windows), which would make the log cost more than the work it measures. Measure private bytes outside.
            $"ws={Environment.WorkingSet / 1048576.0:F1}MB " +
            $"heap={info.HeapSizeBytes / 1048576.0:F1}MB committed={info.TotalCommittedBytes / 1048576.0:F1}MB " +
            $"loh={info.GenerationInfo[3].SizeAfterBytes / 1048576.0:F1}MB alloc={(allocated - _lastAllocated) / span / 1024:F0}KB/s " +
            $"ui-alloc={(uiAllocated - _lastUiAllocated) / span / 1024:F0}KB/s " +
            $"gc={GC.CollectionCount(0)}/{GC.CollectionCount(1)}/{GC.CollectionCount(2)}");
        foreach (var counter in Enum.GetValues<PerfCounter>())
        {
            var (calls, milliseconds, bytes) = PerfCounters.Read(counter);
            var index = (int)counter;
            var callRate = (calls - _calls[index]) / span;
            var cost = (milliseconds - _milliseconds[index]) / span;
            var allocation = (bytes - _bytes[index]) / span / 1024;
            _calls[index] = calls;
            _milliseconds[index] = milliseconds;
            _bytes[index] = bytes;
            line.Append(CultureInfo.InvariantCulture,
                $" | {counter} {callRate:F1}/s {cost:F2}ms/s {allocation:F0}KB/s");
        }

        line.AppendLine();
        _lastSeconds = seconds;
        _lastCpu = cpu;
        _lastAllocated = allocated;
        _lastUiAllocated = uiAllocated;
        return line.ToString();
    }

    /// <summary>Bytes the UI thread allocated so far (asked on the UI thread; 0 when it does not answer in time).</summary>
    private static long UiThreadAllocated()
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            return GC.GetAllocatedBytesForCurrentThread();
        }

        var operation = Dispatcher.UIThread.InvokeAsync(GC.GetAllocatedBytesForCurrentThread, DispatcherPriority.Send);
        return operation.GetTask().Wait(TimeSpan.FromSeconds(1)) ? operation.Result : 0;
    }
}
