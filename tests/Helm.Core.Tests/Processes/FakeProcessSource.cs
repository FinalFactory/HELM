using System.Diagnostics.CodeAnalysis;
using Helm.Core.Processes;
using Helm.Core.Sensors;
using Helm.Core.Tests.Fakes;

namespace Helm.Core.Tests.Processes;

internal sealed class FakeProcessSource : IProcessSource
{
    public const ProcessFields AllFields = ProcessFields.ParentProcessId | ProcessFields.StartTime |
        ProcessFields.CpuTime | ProcessFields.WorkingSet | ProcessFields.PrivateBytes | ProcessFields.ThreadCount |
        ProcessFields.HandleCount | ProcessFields.IoBytes;

    public ProcessFields SupportedFields { get; set; } = AllFields;

    /// <summary>What the next read returns; tests change it between reads.</summary>
    public List<ProcessCounters> Processes { get; } = [];

    /// <summary>Details by (pid, start); a missing entry means "unknown".</summary>
    public Dictionary<(int Pid, long Start), ProcessDetails> Details { get; } = [];

    public bool Fail { get; set; }

    public int ReadCount { get; private set; }

    public int DetailCalls { get; private set; }

    public bool Read(List<ProcessCounters> processes)
    {
        ReadCount++;
        processes.Clear();
        if (Fail)
        {
            return false;
        }

        // An index loop: List.AddRange would be fine too, but this keeps the allocation tests honest.
        for (var i = 0; i < Processes.Count; i++)
        {
            processes.Add(Processes[i]);
        }

        return true;
    }

    public bool TryGetDetails(int processId, long startTimeTicks, [MaybeNullWhen(false)] out ProcessDetails details)
    {
        DetailCalls++;
        if (Details.TryGetValue((processId, startTimeTicks), out var found))
        {
            details = found;
            return true;
        }

        details = null!;
        return false;
    }

    /// <summary>Adds a process with details and returns its index in <see cref="Processes"/>.</summary>
    public int Add(int pid, long start, string name, string? path = null, string? user = null, ulong cpuTicks = 0,
        ulong ioRead = 0, ulong ioWrite = 0, int threads = 1)
    {
        Processes.Add(new ProcessCounters
        {
            ProcessId = pid,
            ParentProcessId = 1,
            StartTimeTicks = start,
            CpuTimeTicks = cpuTicks,
            WorkingSetBytes = 4096,
            PrivateBytes = 2048,
            ThreadCount = threads,
            HandleCount = 10,
            IoReadBytes = ioRead,
            IoWriteBytes = ioWrite,
        });
        Details[(pid, start)] = new ProcessDetails(name, path, null, user);
        return Processes.Count - 1;
    }

    /// <summary>Changes one process's counters in place.</summary>
    public void Update(int index, Func<ProcessCounters, ProcessCounters> change) =>
        Processes[index] = change(Processes[index]);
}

/// <summary>Drives a tracker as the sampler would: one frame per tick.</summary>
internal static class TrackerDriver
{
    private static long _sequence;

    public static void Tick(ProcessTracker tracker, FakeTimeProvider time)
    {
        var frame = new SampleFrame(SensorCatalog.Empty, [], time.GetTimestamp(), time.GetUtcNow(),
            Interlocked.Increment(ref _sequence));
        tracker.OnSample(in frame);
    }
}
