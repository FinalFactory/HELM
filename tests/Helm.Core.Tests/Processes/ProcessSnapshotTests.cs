using Helm.Core.Processes;

namespace Helm.Core.Tests.Processes;

public sealed class ProcessSnapshotTests
{
    private static readonly DateTimeOffset Time = new(2026, 11, 27, 12, 0, 0, TimeSpan.Zero);

    private const ProcessFields Fields = ProcessFields.ParentProcessId | ProcessFields.StartTime;

    private static ProcessInfo Process(int pid, int parent, TimeSpan age) =>
        new(pid, parent, (Time - age).UtcTicks, "p" + pid, null, null, "p" + pid, 0, 0, 0, 0, 0, 0, 0);

    [Fact]
    public void Parent_is_found_by_pid()
    {
        var parent = Process(10, 1, TimeSpan.FromHours(2));
        var child = Process(20, 10, TimeSpan.FromHours(1));
        var snapshot = new ProcessSnapshot(Time, Fields, [child, parent]);

        Assert.Same(parent, snapshot.ParentOf(child));
        Assert.Same(child, snapshot.Find(20));
        Assert.Null(snapshot.Find(99));
        Assert.Null(snapshot.ParentOf(parent)); // pid 1 is not in the list
    }

    [Fact]
    public void A_parent_pid_reused_by_a_later_process_is_not_the_parent()
    {
        var child = Process(20, 10, TimeSpan.FromHours(1));
        var later = Process(10, 1, TimeSpan.FromMinutes(5));

        Assert.Null(new ProcessSnapshot(Time, Fields, [child, later]).ParentOf(child));

        // Without start times the reuse cannot be seen: the pid is taken at its word.
        Assert.Same(later, new ProcessSnapshot(Time, ProcessFields.ParentProcessId, [child, later]).ParentOf(child));
    }

    [Fact]
    public void No_parent_without_parent_ids_or_for_a_process_that_is_its_own_parent()
    {
        var parent = Process(10, 1, TimeSpan.FromHours(2));
        var child = Process(20, 10, TimeSpan.FromHours(1));
        var self = Process(0, 0, TimeSpan.FromHours(3));

        Assert.Null(new ProcessSnapshot(Time, ProcessFields.StartTime, [parent, child]).ParentOf(child));
        Assert.Null(new ProcessSnapshot(Time, Fields, [self]).ParentOf(self));
    }
}
