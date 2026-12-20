using System.Runtime.InteropServices;
using Helm.Core.Network;
using Helm.Core.Processes;

namespace Helm.Platform.Windows.Network;

/// <summary>
/// Cumulative network bytes per process id, written by the ETW event thread and copied out by the sampling thread.
/// A short lock per event (a dictionary update) and per copy; the dictionary only grows for new process ids.
/// </summary>
/// <remarks>
/// Counts are per pid, not per (pid, start time): a reused pid continues the previous owner's totals, which the
/// tracker handles because it keys rates by (pid, start time) and primes a new process. Entries without traffic for
/// <see cref="IdleEntryLifetime"/> are dropped at the next copy so exited processes do not accumulate forever (a
/// process that resumes after that starts again from zero, which the tracker treats as a counter reset).
/// </remarks>
internal sealed class ProcessTrafficTable
{
    /// <summary>How long an entry without traffic is kept.</summary>
    public static readonly TimeSpan IdleEntryLifetime = TimeSpan.FromHours(1);

    private readonly Lock _lock = new();
    private readonly Dictionary<int, Totals> _totals = [];
    private readonly Func<long> _clock;

    public ProcessTrafficTable(Func<long>? clockMilliseconds = null)
    {
        _clock = clockMilliseconds ?? (static () => Environment.TickCount64);
    }

    public int Count
    {
        get
        {
            lock (_lock)
            {
                return _totals.Count;
            }
        }
    }

    public void Add(int processId, TrafficDirection direction, uint bytes)
    {
        var now = _clock();
        lock (_lock)
        {
            ref var totals = ref CollectionsMarshal.GetValueRefOrAddDefault(_totals, processId, out _);
            if (direction == TrafficDirection.Receive)
            {
                totals.Received += bytes;
            }
            else
            {
                totals.Sent += bytes;
            }

            totals.LastActivity = now;
        }
    }

    /// <summary>Replaces <paramref name="metrics"/> with the totals (network fields only; GPU left unknown).</summary>
    public void CopyTo(Dictionary<int, ProcessMetrics> metrics)
    {
        metrics.Clear();
        var oldest = _clock() - (long)IdleEntryLifetime.TotalMilliseconds;
        lock (_lock)
        {
            foreach (var (processId, totals) in _totals)
            {
                if (totals.LastActivity < oldest)
                {
                    _totals.Remove(processId);
                    continue;
                }

                metrics[processId] = new ProcessMetrics
                {
                    GpuPercent = double.NaN,
                    NetworkReceivedBytes = totals.Received,
                    NetworkSentBytes = totals.Sent,
                };
            }
        }
    }

    private struct Totals
    {
        public ulong Received;
        public ulong Sent;
        public long LastActivity;
    }
}
