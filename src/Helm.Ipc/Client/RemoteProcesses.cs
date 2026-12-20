using System.Diagnostics;
using Helm.Core.History;
using Helm.Core.Processes;
using Helm.Ipc.Protocol;

namespace Helm.Ipc.Client;

/// <summary>
/// The collector's per-process history. Answers are cached for a second per question, so a view that asks the same
/// thing on every redraw costs one round trip per second.
/// </summary>
internal sealed class RemoteProcessHistory(RemoteSession session) : IProcessHistory
{
    private static readonly TimeSpan CacheTime = TimeSpan.FromSeconds(1);

    private readonly Lock _lock = new();
    private (DateTimeOffset Moment, int Count, long At, IReadOnlyList<ProcessHistoryEntry> Entries)? _top;
    private (ProcessHistoryReadRequest Request, long At, HistoryPoint[] Points)? _read;

    public IReadOnlyList<ProcessHistoryEntry> GetTop(DateTimeOffset moment, int count)
    {
        lock (_lock)
        {
            if (_top is { } top && top.Moment == moment && top.Count == count &&
                Stopwatch.GetElapsedTime(top.At) < CacheTime)
            {
                return top.Entries;
            }
        }

        var entries = session.TryCall(MessageType.ProcessTop,
            w => MessageCodec.Write(w, new ProcessTopRequest(moment, count)),
            static (ref MessageReader r) => MessageCodec.ReadProcessTop(ref r), out var result)
            ? result
            : [];
        lock (_lock)
        {
            _top = (moment, count, Stopwatch.GetTimestamp(), entries);
        }

        return entries;
    }

    public int Read(string groupKey, ProcessMetric metric, DateTimeOffset oldest, DateTimeOffset newest,
        TimeSpan resolution, Span<HistoryPoint> destination)
    {
        ArgumentNullException.ThrowIfNull(groupKey);
        if (destination.IsEmpty || newest < oldest)
        {
            return 0;
        }

        var request = new ProcessHistoryReadRequest(groupKey, metric, oldest, newest, resolution,
            Math.Min(destination.Length, IpcProtocol.MaxHistoryPointsPerRequest));
        HistoryPoint[]? points = null;
        lock (_lock)
        {
            if (_read is { } read && read.Request == request && Stopwatch.GetElapsedTime(read.At) < CacheTime)
            {
                points = read.Points;
            }
        }

        if (points is null)
        {
            points = session.TryCall(MessageType.ProcessHistoryRead, w => MessageCodec.Write(w, request),
                static (ref MessageReader r) => MessageCodec.ReadPoints(ref r), out var result)
                ? result
                : [];
            lock (_lock)
            {
                _read = (request, Stopwatch.GetTimestamp(), points);
            }
        }

        var count = Math.Min(points.Length, destination.Length);
        points.AsSpan(0, count).CopyTo(destination);
        return count;
    }
}

/// <summary>Process actions carried out by the collector (which may run with more rights than the UI).</summary>
internal sealed class RemoteProcessControl(RemoteSession session) : IProcessControl
{
    public bool TryTerminate(int processId, long startTimeTicks, out string? failure) =>
        Act(MessageType.TerminateProcess, new ProcessActionRequest(processId, startTimeTicks, ProcessPriority.Normal),
            out failure);

    public bool TrySetPriority(int processId, long startTimeTicks, ProcessPriority priority, out string? failure) =>
        Act(MessageType.SetProcessPriority, new ProcessActionRequest(processId, startTimeTicks, priority), out failure);

    private bool Act(MessageType type, ProcessActionRequest request, out string? failure)
    {
        if (!session.TryCall(type, w => MessageCodec.Write(w, request),
                static (ref MessageReader r) => MessageCodec.ReadProcessActionResult(ref r), out var result,
                TimeSpan.FromSeconds(10)))
        {
            failure = "The collector did not answer.";
            return false;
        }

        failure = result.Failure;
        return result.Succeeded;
    }
}
