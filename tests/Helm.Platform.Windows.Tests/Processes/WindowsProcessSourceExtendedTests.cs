using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Helm.Core.Processes;
using Helm.Platform.Windows.Processes;
using Xunit.Abstractions;
using static Helm.Platform.Windows.Interop.NativeMethods;

namespace Helm.Platform.Windows.Tests.Processes;

/// <summary>The Task-Manager-level fields: memory details, I/O operations, status, GUI objects and details.</summary>
[Collection(ProcessMeasurementGroup.Name)]
[SupportedOSPlatform("windows")]
public sealed partial class WindowsProcessSourceExtendedTests(ITestOutputHelper output)
{
    [WindowsFact]
    public void Thread_information_layout_matches_the_sdk()
    {
        // Checked with MSVC against winternl.h of SDK 10.0.26100 (sizeof 80, StartAddress 32, ClientId 40,
        // Priority 56, ThreadState 68, WaitReason 72).
        Assert.Equal(0x50, Unsafe.SizeOf<SystemThreadInfo>());
        Assert.Equal(0x20, Marshal.OffsetOf<SystemThreadInfo>(nameof(SystemThreadInfo.StartAddress)));
        Assert.Equal(0x28, Marshal.OffsetOf<SystemThreadInfo>(nameof(SystemThreadInfo.UniqueProcess)));
        Assert.Equal(0x30, Marshal.OffsetOf<SystemThreadInfo>(nameof(SystemThreadInfo.UniqueThread)));
        Assert.Equal(0x38, Marshal.OffsetOf<SystemThreadInfo>(nameof(SystemThreadInfo.Priority)));
        Assert.Equal(0x44, Marshal.OffsetOf<SystemThreadInfo>(nameof(SystemThreadInfo.ThreadState)));
        Assert.Equal(0x48, Marshal.OffsetOf<SystemThreadInfo>(nameof(SystemThreadInfo.WaitReason)));
    }

    [WindowsFact]
    public unsafe void Thread_records_after_the_entry_belong_to_the_process()
    {
        // The live check of the layout: the client ids of the records that follow this process's entry name this
        // process and its threads.
        var size = 4 << 20;
        var buffer = NativeMemory.Alloc((nuint)size);
        try
        {
            uint returned;
            Assert.True(NtQuerySystemInformation(SysInfoClassProcess, buffer, (uint)size, &returned) >= 0);
            var entry = (byte*)buffer;
            SystemProcessInfo* self = null;
            while (true)
            {
                var info = (SystemProcessInfo*)entry;
                if ((int)info->UniqueProcessId == Environment.ProcessId)
                {
                    self = info;
                    break;
                }

                if (info->NextEntryOffset == 0)
                {
                    break;
                }

                entry += info->NextEntryOffset;
            }

            Assert.True(self != null);
            using var current = Process.GetCurrentProcess();
            var known = current.Threads.Cast<ProcessThread>().Select(t => t.Id).ToHashSet();
            var threads = (SystemThreadInfo*)(self + 1);
            var matched = 0;
            for (var i = 0; i < self->NumberOfThreads; i++)
            {
                Assert.Equal(Environment.ProcessId, (int)threads[i].UniqueProcess);
                matched += known.Contains((int)threads[i].UniqueThread) ? 1 : 0;
                Assert.InRange(threads[i].ThreadState, 0u, 9u);
                Assert.InRange(threads[i].WaitReason, 0u, 50u);
            }

            output.WriteLine($"{self->NumberOfThreads} thread records, {matched} match Process.Threads ({known.Count})");
            Assert.True(matched > self->NumberOfThreads / 2);
        }
        finally
        {
            NativeMemory.Free(buffer);
        }
    }

    /// <summary>
    /// Private bytes are the private working set (Task Manager's "Memory" / "Memory (active private working set)"),
    /// commit is the private commit charge ("Commit size"). Committing 256 MiB without touching it moves only the
    /// commit; touching the pages moves the private working set too.
    /// </summary>
    [WindowsFact]
    public unsafe void Private_bytes_are_the_private_working_set_and_commit_is_the_commit_charge()
    {
        const long size = 256L * 1024 * 1024;
        using var source = WindowsProcessSource.Create();
        var before = Self(source);
        var block = (byte*)NativeMemory.Alloc((nuint)size); // Large blocks are committed by VirtualAlloc, not touched.
        try
        {
            var committed = Self(source);
            for (long offset = 0; offset < size; offset += 4096)
            {
                block[offset] = 1;
            }

            var touched = Self(source);
            output.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"MiB private/commit: before {Mib(before.PrivateBytes)}/{Mib(before.CommitBytes)}, committed " +
                $"{Mib(committed.PrivateBytes)}/{Mib(committed.CommitBytes)}, touched " +
                $"{Mib(touched.PrivateBytes)}/{Mib(touched.CommitBytes)}"));

            Assert.True(committed.CommitBytes >= before.CommitBytes + (ulong)(size * 0.9), "commit did not grow");
            Assert.True((long)committed.PrivateBytes - (long)before.PrivateBytes < size / 4,
                "an untouched commit counted as private working set");
            Assert.True(touched.PrivateBytes >= committed.PrivateBytes + (ulong)(size * 0.8),
                "touched pages did not count as private working set");
            Assert.True(touched.PrivateBytes <= touched.WorkingSetBytes);
            Assert.True(touched.PrivateBytes < touched.CommitBytes + (64 * 1024 * 1024));
        }
        finally
        {
            NativeMemory.Free(block);
        }

        static ProcessCounters Self(WindowsProcessSource source)
        {
            var processes = new List<ProcessCounters>();
            Assert.True(source.Read(processes));
            return Assert.Single(processes, p => p.ProcessId == Environment.ProcessId);
        }

        static string Mib(ulong bytes) => (bytes / (1024.0 * 1024)).ToString("F1", CultureInfo.InvariantCulture);
    }

    [WindowsFact]
    public void Extended_counters_of_the_current_process_are_plausible()
    {
        using var source = WindowsProcessSource.Create();
        var processes = new List<ProcessCounters>();
        Assert.True(source.Read(processes));
        var self = Assert.Single(processes, p => p.ProcessId == Environment.ProcessId);
        using var current = Process.GetCurrentProcess();

        Assert.Equal(ProcessFields.GuiObjects, self.Missing); // off by default
        Assert.True(self.PeakWorkingSetBytes >= self.WorkingSetBytes);
        Assert.True(self.PageFaults > 1000);
        Assert.True(self.CommitBytes > 1024 * 1024);
        Assert.True(self.PagedPoolBytes > 0);
        Assert.True(self.NonPagedPoolBytes > 0);
        Assert.Equal(current.BasePriority, self.BasePriority);
        Assert.Equal(current.SessionId, self.SessionId);
        Assert.True(self.IoReadOperations > 0);
        Assert.True(self.IoOtherOperations > 0);
        Assert.Equal(ProcessStatus.Running, self.Status);

        var system = Assert.Single(processes, p => p.ProcessId == 4);
        Assert.Equal(0, system.SessionId);
        Assert.Equal(ProcessStatus.Running, system.Status);

        // Same numbers as GetProcessMemoryInfo through .NET (read later, so allow for growth).
        Assert.InRange((long)self.PeakWorkingSetBytes, current.PeakWorkingSet64 / 2, current.PeakWorkingSet64 * 2);
        Assert.InRange((long)self.CommitBytes, current.PagedMemorySize64 / 2, current.PagedMemorySize64 * 2);
    }

    [WindowsFact]
    public void A_suspended_process_is_reported_suspended_and_running_again_after_resume()
    {
        using var child = StartPing();
        try
        {
            using var source = WindowsProcessSource.Create();
            var processes = new List<ProcessCounters>();
            Assert.True(source.Read(processes));
            Assert.Equal(ProcessStatus.Running, Assert.Single(processes, p => p.ProcessId == child.Id).Status);

            // Suspending and resuming are asynchronous: each thread acts on it when it next runs (a kernel APC), which
            // under load can take a moment, so the status is read until it changes (bounded).
            Assert.Equal(0, NtSuspendProcess(child.Handle));
            Assert.Equal(ProcessStatus.Suspended, StatusOnceSettled(source, processes, child.Id, ProcessStatus.Suspended));

            Assert.Equal(0, NtResumeProcess(child.Handle));
            Assert.Equal(ProcessStatus.Running, StatusOnceSettled(source, processes, child.Id, ProcessStatus.Running));

            var suspended = processes.Count(p => p.Status == ProcessStatus.Suspended);
            output.WriteLine($"{suspended} of {processes.Count} processes are suspended on this machine");
        }
        finally
        {
            child.Kill();
            child.WaitForExit(10_000);
        }
    }

    private ProcessStatus StatusOnceSettled(WindowsProcessSource source, List<ProcessCounters> processes,
        int processId, ProcessStatus expected)
    {
        var watch = Stopwatch.StartNew();
        ProcessStatus status;
        do
        {
            Assert.True(source.Read(processes));
            status = Assert.Single(processes, p => p.ProcessId == processId).Status;
            if (status == expected)
            {
                break;
            }

            Thread.Sleep(20);
        }
        while (watch.Elapsed < TimeSpan.FromSeconds(5));

        output.WriteLine($"{expected} after {watch.Elapsed.TotalMilliseconds:F0} ms");
        return status;
    }

    [WindowsFact]
    public unsafe void Status_rule_needs_every_thread_waiting_suspended()
    {
        var size = sizeof(SystemProcessInfo) + (3 * sizeof(SystemThreadInfo));
        var buffer = stackalloc byte[size];
        new Span<byte>(buffer, size).Clear();
        var info = (SystemProcessInfo*)buffer;
        var threads = (SystemThreadInfo*)(info + 1);
        info->NumberOfThreads = 3;
        for (var i = 0; i < 3; i++)
        {
            threads[i].ThreadState = ThreadStateWaiting;
            threads[i].WaitReason = WaitReasonSuspended;
        }

        Assert.True(WindowsProcessSource.TryGetStatus(info, buffer + size, out var status));
        Assert.Equal(ProcessStatus.Suspended, status);

        threads[1].WaitReason = 6; // UserRequest: an ordinary wait
        Assert.True(WindowsProcessSource.TryGetStatus(info, buffer + size, out status));
        Assert.Equal(ProcessStatus.Running, status);

        threads[1].WaitReason = WaitReasonSuspended;
        threads[2].ThreadState = 2; // Running
        Assert.True(WindowsProcessSource.TryGetStatus(info, buffer + size, out status));
        Assert.Equal(ProcessStatus.Running, status);

        info->NumberOfThreads = 0;
        Assert.True(WindowsProcessSource.TryGetStatus(info, buffer + size, out status));
        Assert.Equal(ProcessStatus.Running, status);

        // Thread records past the end of the entry are a layout error, not a status.
        info->NumberOfThreads = 4;
        Assert.False(WindowsProcessSource.TryGetStatus(info, buffer + size, out _));
    }

    [WindowsFact]
    public void Architecture_maps_the_machine_types()
    {
        Assert.Equal(ProcessArchitecture.X86, WindowsProcessSource.ToArchitecture(0x014C));
        Assert.Equal(ProcessArchitecture.X64, WindowsProcessSource.ToArchitecture(0x8664));
        Assert.Equal(ProcessArchitecture.Arm, WindowsProcessSource.ToArchitecture(0x01C4));
        Assert.Equal(ProcessArchitecture.Arm64, WindowsProcessSource.ToArchitecture(0xAA64));
        Assert.Equal(ProcessArchitecture.Unknown, WindowsProcessSource.ToArchitecture(0));
    }

    [WindowsFact]
    public void Details_carry_elevation_architecture_and_description()
    {
        using var child = StartPing();
        try
        {
            using var source = WindowsProcessSource.Create();
            var processes = new List<ProcessCounters>();
            Assert.True(source.Read(processes));
            var self = Assert.Single(processes, p => p.ProcessId == Environment.ProcessId);
            var cmd = Assert.Single(processes, p => p.ProcessId == child.Id);

            Assert.True(source.TryGetDetails(self.ProcessId, self.StartTimeTicks, out var details));
            Assert.Equal(Environment.IsPrivilegedProcess, details.IsElevated);
            Assert.Equal(RuntimeInformation.ProcessArchitecture == Architecture.X64
                ? ProcessArchitecture.X64
                : ProcessArchitecture.Arm64, details.Architecture);

            Assert.True(source.TryGetDetails(cmd.ProcessId, cmd.StartTimeTicks, out var cmdDetails));
            var expected = FileVersionInfo.GetVersionInfo(cmdDetails.ExecutablePath!).FileDescription;
            output.WriteLine($"cmd.exe: '{cmdDetails.Description}', elevated {cmdDetails.IsElevated}, {cmdDetails.Architecture}");
            Assert.False(string.IsNullOrEmpty(cmdDetails.Description));
            Assert.Equal(expected, cmdDetails.Description);
            Assert.Equal(Environment.IsPrivilegedProcess, cmdDetails.IsElevated);

            // A 32-bit process shows as X86 (SysWOW64 has a 32-bit cmd.exe on x64 Windows).
            var wow = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.SystemX86), "cmd.exe");
            if (RuntimeInformation.OSArchitecture == Architecture.X64 && File.Exists(wow))
            {
                using var child32 = StartPing(wow);
                try
                {
                    Assert.True(source.Read(processes));
                    var counters = Assert.Single(processes, p => p.ProcessId == child32.Id);
                    Assert.True(source.TryGetDetails(counters.ProcessId, counters.StartTimeTicks, out var details32));
                    Assert.Equal(ProcessArchitecture.X86, details32.Architecture);
                }
                finally
                {
                    child32.Kill();
                    child32.WaitForExit(10_000);
                }
            }
        }
        finally
        {
            child.Kill();
            child.WaitForExit(10_000);
        }
    }

    [WindowsFact]
    public void Details_of_every_process_report_how_many_have_each_new_fact_and_the_cost()
    {
        using var source = WindowsProcessSource.Create();
        var processes = new List<ProcessCounters>();
        Assert.True(source.Read(processes));
        int elevated = 0, notElevated = 0, unknownElevation = 0, withArchitecture = 0, withDescription = 0;
        var stopwatch = Stopwatch.StartNew();
        foreach (var process in processes)
        {
            source.TryGetDetails(process.ProcessId, process.StartTimeTicks, out var details);
            if (details is null)
            {
                continue;
            }

            elevated += details.IsElevated == true ? 1 : 0;
            notElevated += details.IsElevated == false ? 1 : 0;
            unknownElevation += details.IsElevated is null ? 1 : 0;
            withArchitecture += details.Architecture != ProcessArchitecture.Unknown ? 1 : 0;
            withDescription += details.Description is null ? 0 : 1;
        }

        stopwatch.Stop();
        output.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"{processes.Count} processes: elevated {elevated}, not elevated {notElevated}, unknown {unknownElevation}; " +
            $"architecture {withArchitecture}; description {withDescription}; " +
            $"{stopwatch.Elapsed.TotalMilliseconds:F1} ms for all details (descriptions cached per path)"));
        Assert.True(notElevated > 0);
        Assert.True(withArchitecture > processes.Count / 2);
        Assert.True(withDescription > processes.Count / 3);
    }

    [WindowsFact]
    public void Gui_objects_are_read_only_while_enabled_and_handles_are_released()
    {
        using var source = WindowsProcessSource.Create();
        Assert.Equal(ProcessFields.GuiObjects, source.ExpensiveFields);
        Assert.Equal(ProcessFields.None, source.EnabledExpensiveFields);
        var processes = new List<ProcessCounters>();
        Assert.True(source.Read(processes));
        Assert.All(processes, p => Assert.True((p.Missing & ProcessFields.GuiObjects) != 0));
        Assert.Equal(0, source.GuiHandles);

        source.EnabledExpensiveFields = ProcessFields.GuiObjects | ProcessFields.Gpu; // only its own fields stick
        Assert.Equal(ProcessFields.GuiObjects, source.EnabledExpensiveFields);
        Assert.True(source.Read(processes));
        var read = processes.Where(p => (p.Missing & ProcessFields.GuiObjects) == 0).ToList();
        var explorerId = ExplorerProcessId();
        var explorer = processes.Where(p => p.ProcessId == explorerId).ToList();
        output.WriteLine($"GUI objects read for {read.Count} of {processes.Count} processes, {source.GuiHandles} handles held; " +
            $"explorer: {string.Join(", ", explorer.Select(e => $"GDI {e.GdiObjects}, USER {e.UserObjects}"))}");
        Assert.NotEmpty(read);
        Assert.Contains(read, p => p.ProcessId == Environment.ProcessId);
        Assert.Equal(read.Count, source.GuiHandles);
        if (explorer.Count == 1)
        {
            Assert.True(explorer[0].GdiObjects > 0);
            Assert.True(explorer[0].UserObjects > 0);
        }

        source.EnabledExpensiveFields = ProcessFields.None;
        Assert.True(source.Read(processes));
        Assert.Equal(0, source.GuiHandles);
        Assert.All(processes, p => Assert.True((p.Missing & ProcessFields.GuiObjects) != 0));
    }

    [WindowsFact]
    public void Gui_objects_allocate_nothing_in_steady_state()
    {
        using var source = WindowsProcessSource.Create();
        var processes = new List<ProcessCounters>();
        source.EnabledExpensiveFields = ProcessFields.GuiObjects;
        for (var i = 0; i < 3; i++)
        {
            Assert.True(source.Read(processes));
        }

        // A new process allocates its name once; the minimum over a few reads shows the steady state.
        var minimum = long.MaxValue;
        for (var attempt = 0; attempt < 10 && minimum > 0; attempt++)
        {
            var before = GC.GetAllocatedBytesForCurrentThread();
            source.Read(processes);
            minimum = Math.Min(minimum, GC.GetAllocatedBytesForCurrentThread() - before);
        }

        Assert.Equal(0, minimum);
    }

    [WindowsFact]
    public void Gui_object_cost_with_kept_handles_and_with_opening_per_read()
    {
        // What a read with GUI objects adds: two GetGuiResources calls per kept handle, versus opening and closing
        // every process each time. Wall clock over many rounds (thread CPU time has a 15.6 ms granularity).
        using var source = WindowsProcessSource.Create();
        var processes = new List<ProcessCounters>();
        Assert.True(source.Read(processes));
        var handles = new List<nint>();
        foreach (var process in processes)
        {
            var handle = OpenProcess(ProcessQueryLimitedInformation, 0, (uint)process.ProcessId);
            if (handle != 0)
            {
                handles.Add(handle);
            }
        }

        try
        {
            const int Rounds = 20;
            var kept = Stopwatch.StartNew();
            for (var round = 0; round < Rounds; round++)
            {
                foreach (var handle in handles)
                {
                    _ = GetGuiResources(handle, GuiResourcesGdiObjects);
                    _ = GetGuiResources(handle, GuiResourcesUserObjects);
                }
            }

            kept.Stop();
            var reopened = Stopwatch.StartNew();
            for (var round = 0; round < Rounds; round++)
            {
                foreach (var process in processes)
                {
                    var handle = OpenProcess(ProcessQueryLimitedInformation, 0, (uint)process.ProcessId);
                    if (handle != 0)
                    {
                        _ = GetGuiResources(handle, GuiResourcesGdiObjects);
                        _ = GetGuiResources(handle, GuiResourcesUserObjects);
                        CloseProcessHandle(handle);
                    }
                }
            }

            reopened.Stop();
            output.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"{handles.Count} of {processes.Count} processes openable. Per read: kept handles " +
                $"{kept.Elapsed.TotalMilliseconds / Rounds:F3} ms, open + query + close " +
                $"{reopened.Elapsed.TotalMilliseconds / Rounds:F3} ms"));
        }
        finally
        {
            foreach (var handle in handles)
            {
                CloseProcessHandle(handle);
            }
        }
    }

    [WindowsFact]
    public void An_exited_process_held_open_by_a_handle_is_not_reported_suspended()
    {
        // Whether Windows still lists an exited process while a handle keeps it alive decides how GUI handles are
        // released; either way it must never look suspended.
        using var child = StartPing();
        child.Kill();
        child.WaitForExit(10_000);
        using var source = WindowsProcessSource.Create();
        var processes = new List<ProcessCounters>();
        Assert.True(source.Read(processes));
        var listed = processes.Where(p => p.ProcessId == child.Id).ToList();
        output.WriteLine(listed.Count == 0
            ? "An exited process held by a handle is not listed."
            : $"Listed with {listed[0].ThreadCount} threads, status {listed[0].Status}");
        Assert.All(listed, p => Assert.NotEqual(ProcessStatus.Suspended, p.Status));
    }

    private static int ExplorerProcessId()
    {
        var explorers = Process.GetProcessesByName("explorer");
        try
        {
            using var current = Process.GetCurrentProcess();
            return explorers.FirstOrDefault(p => p.SessionId == current.SessionId)?.Id ?? -1;
        }
        finally
        {
            foreach (var explorer in explorers)
            {
                explorer.Dispose();
            }
        }
    }

    private static Process StartPing(string? cmd = null) =>
        Process.Start(new ProcessStartInfo(cmd ?? Path.Combine(Environment.SystemDirectory, "cmd.exe"),
            "/d /c ping -n 60 127.0.0.1 >nul")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
        }) ?? throw new InvalidOperationException("cmd did not start");

    [LibraryImport("ntdll.dll")]
    private static partial int NtSuspendProcess(nint process);

    [LibraryImport("ntdll.dll")]
    private static partial int NtResumeProcess(nint process);
}
