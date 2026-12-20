using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Helm.Core.Network;
using Helm.Core.Processes;
using Helm.Platform.Windows.Network;
using Xunit.Abstractions;
using static Helm.Platform.Windows.Interop.NativeMethods;

namespace Helm.Platform.Windows.Tests.Network;

/// <summary>
/// Per-app traffic from the Kernel-Network ETW provider. The session needs elevation, which these tests do not have
/// on the development machine: the parser, the table and the callback are tested with synthetic events built from the
/// provider's manifest templates, and the session start is checked to fail cleanly.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class KernelNetworkTests(ITestOutputHelper output)
{
    [WindowsFact]
    public void Etw_layouts_match_the_sdk()
    {
        // MSVC against evntrace.h / evntcons.h of SDK 10.0.26100 (x64).
        Assert.Equal(120, Marshal.SizeOf<EventTraceProperties>());
        Assert.Equal(24, Marshal.OffsetOf<EventTraceProperties>(nameof(EventTraceProperties.WnodeGuid)));
        Assert.Equal(40, Marshal.OffsetOf<EventTraceProperties>(nameof(EventTraceProperties.WnodeClientContext)));
        Assert.Equal(44, Marshal.OffsetOf<EventTraceProperties>(nameof(EventTraceProperties.WnodeFlags)));
        Assert.Equal(48, Marshal.OffsetOf<EventTraceProperties>(nameof(EventTraceProperties.BufferSize)));
        Assert.Equal(64, Marshal.OffsetOf<EventTraceProperties>(nameof(EventTraceProperties.LogFileMode)));
        Assert.Equal(68, Marshal.OffsetOf<EventTraceProperties>(nameof(EventTraceProperties.FlushTimer)));
        Assert.Equal(88, Marshal.OffsetOf<EventTraceProperties>(nameof(EventTraceProperties.EventsLost)));
        Assert.Equal(116, Marshal.OffsetOf<EventTraceProperties>(nameof(EventTraceProperties.LoggerNameOffset)));

        Assert.Equal(448, Marshal.SizeOf<EventTraceLogfile>());
        Assert.Equal(8, Marshal.OffsetOf<EventTraceLogfile>(nameof(EventTraceLogfile.LoggerName)));
        Assert.Equal(28, Marshal.OffsetOf<EventTraceLogfile>(nameof(EventTraceLogfile.ProcessTraceMode)));
        Assert.Equal(424, Marshal.OffsetOf<EventTraceLogfile>(nameof(EventTraceLogfile.EventRecordCallback)));
        Assert.Equal(440, Marshal.OffsetOf<EventTraceLogfile>(nameof(EventTraceLogfile.Context)));

        Assert.Equal(112, Marshal.SizeOf<EventRecord>());
        Assert.Equal(12, Marshal.OffsetOf<EventRecord>(nameof(EventRecord.ProcessId)));
        Assert.Equal(24, Marshal.OffsetOf<EventRecord>(nameof(EventRecord.ProviderId)));
        Assert.Equal(40, Marshal.OffsetOf<EventRecord>(nameof(EventRecord.EventId)));
        Assert.Equal(42, Marshal.OffsetOf<EventRecord>(nameof(EventRecord.Version)));
        Assert.Equal(86, Marshal.OffsetOf<EventRecord>(nameof(EventRecord.UserDataLength)));
        Assert.Equal(96, Marshal.OffsetOf<EventRecord>(nameof(EventRecord.UserData)));
        Assert.Equal(104, Marshal.OffsetOf<EventRecord>(nameof(EventRecord.UserContext)));
    }

    [Theory]
    [InlineData(10, false, true, (int)TrafficDirection.Send, (int)TransportProtocol.Tcp)]
    [InlineData(11, false, false, (int)TrafficDirection.Receive, (int)TransportProtocol.Tcp)]
    [InlineData(26, true, true, (int)TrafficDirection.Send, (int)TransportProtocol.Tcp)]
    [InlineData(27, true, false, (int)TrafficDirection.Receive, (int)TransportProtocol.Tcp)]
    [InlineData(42, false, false, (int)TrafficDirection.Send, (int)TransportProtocol.Udp)]
    [InlineData(43, false, false, (int)TrafficDirection.Receive, (int)TransportProtocol.Udp)]
    [InlineData(58, true, false, (int)TrafficDirection.Send, (int)TransportProtocol.Udp)]
    [InlineData(59, true, false, (int)TrafficDirection.Receive, (int)TransportProtocol.Udp)]
    public void Parses_pid_and_size_of_every_send_and_receive_event(int eventId, bool ipv6, bool tcpSend,
        int direction, int protocol)
    {
        var payload = Payload(pid: 4242, size: 1460, ipv6, tcpSend);

        Assert.True(KernelNetworkEvents.TryParse((ushort)eventId, payload, out var pid, out var bytes,
            out var parsedDirection, out var parsedProtocol));

        Assert.Equal(4242, pid);
        Assert.Equal(1460u, bytes);
        Assert.Equal((TrafficDirection)direction, parsedDirection);
        Assert.Equal((TransportProtocol)protocol, parsedProtocol);

        // One byte short of the manifest template: not this event's layout.
        Assert.False(KernelNetworkEvents.TryParse((ushort)eventId, payload.AsSpan(0, payload.Length - 1), out _,
            out _, out _, out _));
    }

    [Theory]
    [InlineData(12)] // TCPv4 connection attempted
    [InlineData(13)] // closed
    [InlineData(14)] // retransmit: counted when first sent
    [InlineData(15)]
    [InlineData(17)] // connection attempt failed
    [InlineData(18)] // copied in protocol
    [InlineData(30)]
    [InlineData(34)]
    [InlineData(49)]
    [InlineData(0)]
    public void Ignores_events_that_are_not_traffic(int eventId) =>
        Assert.False(KernelNetworkEvents.TryParse((ushort)eventId, Payload(1, 100, ipv6: true, tcpSend: true),
            out _, out _, out _, out _));

    [Fact]
    public void Template_lengths_follow_the_manifest()
    {
        // PID, size, daddr, saddr, dport, sport, [startime, endtime,] seqnum, connid.
        Assert.Equal(36, KernelNetworkEvents.MinimumLength(4, tcpSend: true));
        Assert.Equal(28, KernelNetworkEvents.MinimumLength(4, tcpSend: false));
        Assert.Equal(60, KernelNetworkEvents.MinimumLength(16, tcpSend: true));
        Assert.Equal(52, KernelNetworkEvents.MinimumLength(16, tcpSend: false));
    }

    [Fact]
    public void Table_sums_per_process_and_direction()
    {
        var table = new ProcessTrafficTable(() => 0);
        table.Add(10, TrafficDirection.Receive, 1000);
        table.Add(10, TrafficDirection.Receive, 500);
        table.Add(10, TrafficDirection.Send, 40);
        table.Add(20, TrafficDirection.Send, uint.MaxValue);
        table.Add(20, TrafficDirection.Send, uint.MaxValue);
        var metrics = new Dictionary<int, ProcessMetrics> { [99] = default };

        table.CopyTo(metrics);

        Assert.Equal(2, metrics.Count);
        Assert.Equal(1500UL, metrics[10].NetworkReceivedBytes);
        Assert.Equal(40UL, metrics[10].NetworkSentBytes);
        Assert.Equal(2UL * uint.MaxValue, metrics[20].NetworkSentBytes); // 64-bit totals do not wrap at 4 GiB
        Assert.True(double.IsNaN(metrics[10].GpuPercent));
    }

    [Fact]
    public void Table_drops_processes_without_traffic_for_an_hour()
    {
        long now = 0;
        var table = new ProcessTrafficTable(() => now);
        table.Add(10, TrafficDirection.Receive, 1);
        now = (long)ProcessTrafficTable.IdleEntryLifetime.TotalMilliseconds - 1;
        table.Add(20, TrafficDirection.Receive, 1);
        var metrics = new Dictionary<int, ProcessMetrics>();
        table.CopyTo(metrics);
        Assert.Equal(2, metrics.Count);

        now += 2;
        table.CopyTo(metrics);

        Assert.Equal([20], metrics.Keys);
        Assert.Equal(1, table.Count);
    }

    [WindowsFact]
    public void Table_copy_allocates_nothing_once_the_caller_dictionary_has_grown()
    {
        var table = new ProcessTrafficTable();
        for (var pid = 1; pid <= 200; pid++)
        {
            table.Add(pid, TrafficDirection.Send, 10);
        }

        var metrics = new Dictionary<int, ProcessMetrics>();
        Assert.Equal(0, Sources.SourceTestHelpers.MeasureAllocations(() => table.CopyTo(metrics)));
    }

    [WindowsFact]
    public unsafe void The_etw_callback_counts_events_for_its_source_only()
    {
        using var source = WindowsNetworkTrafficSource.CreateDetached();
        var receive = Payload(pid: 777, size: 1200, ipv6: false, tcpSend: false);
        var send = Payload(pid: 777, size: 300, ipv6: true, tcpSend: true);

        Deliver(source.Context, KernelNetworkEvents.ProviderId, 11, receive);
        Deliver(source.Context, KernelNetworkEvents.ProviderId, 26, send);
        Deliver(source.Context, KernelNetworkEvents.ProviderId, 12, receive);      // not traffic
        Deliver(source.Context, Guid.NewGuid(), 11, receive);                       // another provider
        Deliver(0, KernelNetworkEvents.ProviderId, 11, receive);                    // no context

        var metrics = new Dictionary<int, ProcessMetrics>();
        Assert.True(source.Read(metrics));
        var entry = Assert.Single(metrics);
        Assert.Equal(777, entry.Key);
        Assert.Equal(1200UL, entry.Value.NetworkReceivedBytes);
        Assert.Equal(300UL, entry.Value.NetworkSentBytes);
        Assert.Equal(3, source.Events);
        Assert.Equal(2, source.CountedEvents);
        Assert.Equal(ProcessFields.Network, source.Fields);
    }

    [WindowsFact]
    public void Starting_the_session_without_elevation_fails_with_a_reason_and_leaves_nothing_running()
    {
        using var source = WindowsNetworkTrafficSource.TryStart(out var failure);
        output.WriteLine($"elevated {Environment.IsPrivilegedProcess}: {(source is null ? failure : "session started")}");
        if (Environment.IsPrivilegedProcess)
        {
            Assert.NotNull(source);
            return;
        }

        Assert.Null(source);
        Assert.Contains("access denied", failure, StringComparison.Ordinal);
        Assert.Equal(
            "Per-app network traffic needs HELM running as administrator (or the HELM service).",
            WindowsNetworkTrafficSource.NeedsElevation);
    }

    [WindowsFact]
    public void Every_source_has_its_own_session_name_that_names_its_process()
    {
        using var first = WindowsNetworkTrafficSource.CreateDetached();
        using var second = WindowsNetworkTrafficSource.CreateDetached();
        using var self = Process.GetCurrentProcess();
        var start = self.StartTime.ToUniversalTime().ToFileTimeUtc();
        output.WriteLine($"{first.SessionName} | {second.SessionName}");

        // One fixed name let a second elevated instance stop the first one's session.
        Assert.NotEqual(first.SessionName, second.SessionName);
        foreach (var name in (string[])[first.SessionName, second.SessionName])
        {
            Assert.StartsWith(WindowsNetworkTrafficSource.SessionPrefix, name, StringComparison.Ordinal);
            Assert.True(WindowsNetworkTrafficSource.TryParseOwner(name, out var pid, out var created));
            Assert.Equal(Environment.ProcessId, pid);
            Assert.Equal(start, created);
            Assert.True(WindowsNetworkTrafficSource.IsProcessRunning(pid, created));
            Assert.False(WindowsNetworkTrafficSource.IsLeftover(name, WindowsNetworkTrafficSource.IsProcessRunning));
        }
    }

    [WindowsTheory]
    [InlineData("HELM-Network-4242-1dc3a0b2c4d5e6f-1", true, true)]
    [InlineData("HELM-Network-4242-1dc3a0b2c4d5e6f-1", false, false)]
    [InlineData("HELM-Network-4242-1dc3a0b2c4d5e6f-1", null, false)] // Cannot tell (access denied): keep it.
    [InlineData("HELM-Network-4242-0-1", true, false)] // Creator could not read its start time: keep it.
    [InlineData("HELM-Network", true, false)] // The old fixed name: its owner cannot be told, so never touched.
    [InlineData("HELM-Network-4242", true, false)]
    [InlineData("HELM-Network-x-1-1", true, false)]
    [InlineData("HELM-Network-0-1-1", true, false)]
    [InlineData("EventLog-System", true, false)]
    public void Only_sessions_whose_process_is_gone_are_leftovers(string name, bool? gone, bool leftover)
    {
        Assert.Equal(leftover, WindowsNetworkTrafficSource.IsLeftover(name, (pid, created) =>
        {
            Assert.Equal(4242, pid);
            Assert.Equal(0x1dc3a0b2c4d5e6fL, created);
            return gone is null ? null : !gone.Value;
        }));
    }

    [WindowsFact]
    public void A_process_counts_as_running_only_with_its_own_start_time()
    {
        using var child = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"),
            "/d /c exit 0") { UseShellExecute = false, CreateNoWindow = true })!;
        var pid = child.Id;
        var created = child.StartTime.ToUniversalTime().ToFileTimeUtc();
        child.WaitForExit();
        using var self = Process.GetCurrentProcess();
        var ownStart = self.StartTime.ToUniversalTime().ToFileTimeUtc();

        Assert.True(WindowsNetworkTrafficSource.IsProcessRunning(Environment.ProcessId, ownStart));
        Assert.False(WindowsNetworkTrafficSource.IsProcessRunning(Environment.ProcessId, ownStart + 1)); // pid reused
        Assert.False(WindowsNetworkTrafficSource.IsProcessRunning(pid, created)); // exited (we still hold a handle)
        Assert.False(WindowsNetworkTrafficSource.IsProcessRunning(int.MaxValue - 3, created)); // no such process
    }

    [WindowsFact]
    public void Listing_sessions_works_or_is_empty_without_rights()
    {
        var sessions = WindowsNetworkTrafficSource.ListSessions();
        output.WriteLine($"elevated {Environment.IsPrivilegedProcess}: {sessions.Count} sessions visible: " +
            string.Join(", ", sessions.Take(10)));
        Assert.All(sessions, s => Assert.False(string.IsNullOrEmpty(s)));
        Assert.Empty(WindowsNetworkTrafficSource.StopLeftoverSessions(static (_, _) => true));
    }

    [WindowsFact]
    public void Two_sources_run_side_by_side_without_stopping_each_other()
    {
        if (!Environment.IsPrivilegedProcess)
        {
            output.WriteLine("Needs elevation (starting a Kernel-Network session); skipped.");
            return;
        }

        using var first = WindowsNetworkTrafficSource.TryStart(out var failure);
        Assert.NotNull(first);
        using (var second = WindowsNetworkTrafficSource.TryStart(out failure))
        {
            Assert.NotNull(second);
            Assert.True(SessionExists(first.SessionName));
            Assert.True(SessionExists(second.SessionName));
            Thread.Sleep(TimeSpan.FromSeconds(1.5));
            Assert.True(first.Read(new Dictionary<int, ProcessMetrics>()), "the first source's session was stopped");
        }

        Assert.True(first.Read(new Dictionary<int, ProcessMetrics>()), "disposing the second stopped the first");
        Assert.True(SessionExists(first.SessionName));
    }

    [WindowsFact]
    public unsafe void Sessions_of_exited_instances_are_stopped_and_those_of_running_ones_are_kept()
    {
        // Simulates a crash: sessions with HELM's names that nobody stops. Creating a session needs administrator
        // rights or membership in Performance Log Users; enabling Kernel-Network needs administrator rights.
        using var child = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"),
            "/d /c exit 0") { UseShellExecute = false, CreateNoWindow = true })!;
        var dead = WindowsNetworkTrafficSource.InstanceSessionName(child.Id,
            child.StartTime.ToUniversalTime().ToFileTimeUtc(), 1);
        child.WaitForExit();
        using var self = Process.GetCurrentProcess();
        var alive = WindowsNetworkTrafficSource.InstanceSessionName(Environment.ProcessId,
            self.StartTime.ToUniversalTime().ToFileTimeUtc(), 9999);
        if (!StartBareSession(dead, out var error))
        {
            output.WriteLine($"Cannot create an ETW session here ({WindowsNetworkTrafficSource.Describe(error)}); skipped.");
            return;
        }

        try
        {
            Assert.True(StartBareSession(alive, out error), WindowsNetworkTrafficSource.Describe(error));
            using (var source = WindowsNetworkTrafficSource.TryStart(out var failure))
            {
                output.WriteLine(source is null ? failure : "session started");
                Assert.False(SessionExists(dead));
                Assert.True(SessionExists(alive));
            }

            Assert.True(SessionExists(alive));
        }
        finally
        {
            WindowsNetworkTrafficSource.StopSession(dead);
            WindowsNetworkTrafficSource.StopSession(alive);
        }
    }

    private static unsafe bool StartBareSession(string name, out uint error)
    {
        var bytes = sizeof(EventTraceProperties) + ((name.Length + 1) * 2);
        var properties = (EventTraceProperties*)NativeMemory.AllocZeroed((nuint)bytes);
        try
        {
            properties->WnodeBufferSize = (uint)bytes;
            properties->WnodeFlags = WnodeFlagTracedGuid;
            properties->WnodeClientContext = 1;
            properties->LogFileMode = EventTraceRealTimeMode;
            properties->LoggerNameOffset = (uint)sizeof(EventTraceProperties);
            ulong session;
            fixed (char* text = name)
            {
                error = StartTrace(&session, text, properties);
            }

            return error == 0;
        }
        finally
        {
            NativeMemory.Free(properties);
        }
    }

    private static unsafe bool SessionExists(string name)
    {
        var bytes = sizeof(EventTraceProperties) + 1024;
        var properties = (EventTraceProperties*)NativeMemory.AllocZeroed((nuint)bytes);
        try
        {
            properties->WnodeBufferSize = (uint)bytes;
            properties->LoggerNameOffset = (uint)sizeof(EventTraceProperties);
            properties->LogFileNameOffset = (uint)sizeof(EventTraceProperties) + 512;
            fixed (char* text = name)
            {
                return ControlTrace(0, text, properties, EventTraceControlQuery) != ErrorWmiInstanceNotFound;
            }
        }
        finally
        {
            NativeMemory.Free(properties);
        }
    }

    [WindowsFact]
    public void A_disposed_source_reads_nothing()
    {
        var source = WindowsNetworkTrafficSource.CreateDetached();
        source.Dispose();
        source.Dispose();
        var metrics = new Dictionary<int, ProcessMetrics> { [1] = default };
        Assert.False(source.Read(metrics));
        Assert.Empty(metrics);
    }

    private static unsafe void Deliver(nint context, Guid provider, ushort eventId, byte[] payload)
    {
        fixed (byte* data = payload)
        {
            var record = default(EventRecord);
            record.ProviderId = provider;
            record.EventId = eventId;
            record.UserData = data;
            record.UserDataLength = (ushort)payload.Length;
            record.UserContext = context;
            WindowsNetworkTrafficSource.Callback(&record);
        }
    }

    /// <summary>A payload laid out like the manifest template (addresses and ports are filler).</summary>
    private static byte[] Payload(uint pid, uint size, bool ipv6, bool tcpSend)
    {
        var payload = new byte[KernelNetworkEvents.MinimumLength(ipv6 ? 16 : 4, tcpSend)];
        BinaryPrimitives.WriteUInt32LittleEndian(payload, pid);
        BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(4), size);
        payload.AsSpan(8).Fill(0xAB);
        return payload;
    }
}
