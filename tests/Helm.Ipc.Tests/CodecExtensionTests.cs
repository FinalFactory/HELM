using Helm.Core.Diagnosis;
using Helm.Core.History;
using Helm.Core.Processes;
using Helm.Core.SystemInfo;
using Helm.Ipc.Protocol;
using Helm.Runtime;
using Helm.Runtime.Settings;

namespace Helm.Ipc.Tests;

/// <summary>
/// Fields and messages added after protocol version 1 shipped: new messages round-trip, appended fields round-trip,
/// and messages without the appended fields (an older peer) still decode.
/// </summary>
public sealed class CodecExtensionTests
{
    private static readonly DateTimeOffset Time = new(2026, 10, 11, 14, 3, 12, 500, TimeSpan.FromHours(2));

    private static T RoundTrip<T>(Action<MessageWriter> write, PayloadDecoder<T> read, Action<MessageWriter, T> writeBack)
    {
        var writer = new MessageWriter();
        writer.Start(MessageType.Frame, 1);
        write(writer);
        var bytes = writer.ToArray();
        var reader = new MessageReader(bytes.AsSpan(IpcProtocol.HeaderBytes));
        var value = read(ref reader);
        Assert.Equal(0, reader.Remaining);
        writer.Start(MessageType.Frame, 1);
        writeBack(writer, value);
        Assert.Equal(bytes, writer.ToArray());
        return value;
    }

    private static T Decode<T>(byte[] payload, PayloadDecoder<T> read)
    {
        var reader = new MessageReader(payload);
        return read(ref reader);
    }

    /// <summary>The payload of <paramref name="write"/> without its last <paramref name="cut"/> bytes (an older peer).</summary>
    private static byte[] Without(Action<MessageWriter> write, int cut)
    {
        var writer = new MessageWriter();
        writer.Start(MessageType.Frame, 1);
        write(writer);
        var bytes = writer.ToArray()[IpcProtocol.HeaderBytes..];
        return bytes[..^cut];
    }

    internal static Incident SampleIncident(int seconds = 0) => new(
        Guid.Parse("2f1c7a4e-5d6b-4c3a-9e8f-0123456789ab"), Time.AddSeconds(seconds), IncidentKind.Hang,
        TimeSpan.FromMilliseconds(1234), "Explorer (\"Downloads\") did not respond for 1.2 s.",
        ["The window belongs to process 42.", "Disk 4 active time rose to 100.0 % (normal 3.0 %)."],
        ["Stack and wait analysis needs tracing, which is not available in this version."],
        [new ProcessHistoryEntry("C:/WINDOWS/EXPLORER.EXE", "explorer", 3.5, 250e6)]);

    private static void AssertSame(Incident expected, Incident actual)
    {
        Assert.Equal(expected.Id, actual.Id);
        Assert.Equal(expected.Time, actual.Time);
        Assert.Equal(expected.Time.Offset, actual.Time.Offset);
        Assert.Equal(expected.Kind, actual.Kind);
        Assert.Equal(expected.Duration, actual.Duration);
        Assert.Equal(expected.Summary, actual.Summary);
        Assert.Equal(expected.Evidence, actual.Evidence);
        Assert.Equal(expected.Limitations, actual.Limitations);
        Assert.Equal(expected.TopProcesses, actual.TopProcesses);
    }

    [Fact]
    public void Incidents_round_trip_with_and_without_a_changed_one()
    {
        var first = SampleIncident();
        var second = SampleIncident(5) with { Id = Guid.NewGuid(), Kind = IncidentKind.UserMarked, Duration = TimeSpan.Zero };
        var message = RoundTrip(w => MessageCodec.Write(w, new IncidentsMessage(second, [second, first])),
            static (ref MessageReader r) => MessageCodec.ReadIncidents(ref r), MessageCodec.Write);
        AssertSame(second, message.Changed!);
        Assert.Equal(2, message.Incidents.Count);
        AssertSame(first, message.Incidents[1]);

        var none = RoundTrip(w => MessageCodec.Write(w, new IncidentsMessage(null, [])),
            static (ref MessageReader r) => MessageCodec.ReadIncidents(ref r), MessageCodec.Write);
        Assert.Null(none.Changed);
        Assert.Empty(none.Incidents);

        Assert.Null(RoundTrip(w => MessageCodec.WriteOptionalIncident(w, null),
            static (ref MessageReader r) => MessageCodec.ReadOptionalIncident(ref r), MessageCodec.WriteOptionalIncident));
        AssertSame(first, RoundTrip(w => MessageCodec.WriteOptionalIncident(w, first),
            static (ref MessageReader r) => MessageCodec.ReadOptionalIncident(ref r), MessageCodec.WriteOptionalIncident)!);
    }

    [Fact]
    public void System_lists_round_trip_and_null_means_not_available()
    {
        ServiceInfo[] services =
        [
            new("wuauserv", "Windows Update", "Updates.", ServiceState.Running, ServiceStartMode.AutomaticDelayed, 1234,
                "LocalSystem", @"C:\WINDOWS\system32\svchost.exe -k netsvcs"),
            new("sshd.service", "sshd.service", null, ServiceState.Stopped, ServiceStartMode.Disabled, null, null, null),
        ];
        var decodedServices = RoundTrip(w => MessageCodec.Write(w, (IReadOnlyList<ServiceInfo>)services),
            static (ref MessageReader r) => MessageCodec.ReadServices(ref r),
            static (w, v) => MessageCodec.Write(w, (IReadOnlyList<ServiceInfo>?)v));
        Assert.Equal(services, decodedServices);
        Assert.Null(RoundTrip(w => MessageCodec.Write(w, (IReadOnlyList<ServiceInfo>?)null),
            static (ref MessageReader r) => MessageCodec.ReadServices(ref r),
            static (w, v) => MessageCodec.Write(w, (IReadOnlyList<ServiceInfo>?)v)));

        StartupItem[] items =
        [
            new("Discord", "\"C:\\Users\\me\\Discord.exe\" --start-minimized", @"HKCU\Software\Microsoft\Windows\CurrentVersion\Run",
                StartupScope.User, false),
            new("cups", "/usr/sbin/cupsd", "/etc/xdg/autostart", StartupScope.Machine, true),
        ];
        Assert.Equal(items, RoundTrip(w => MessageCodec.Write(w, (IReadOnlyList<StartupItem>)items),
            static (ref MessageReader r) => MessageCodec.ReadStartupItems(ref r),
            static (w, v) => MessageCodec.Write(w, (IReadOnlyList<StartupItem>?)v)));
        Assert.Null(RoundTrip(w => MessageCodec.Write(w, (IReadOnlyList<StartupItem>?)null),
            static (ref MessageReader r) => MessageCodec.ReadStartupItems(ref r),
            static (w, v) => MessageCodec.Write(w, (IReadOnlyList<StartupItem>?)v)));

        UserSession[] users =
        [
            new("alice", "HOST", 1, "Active", "Console", Time),
            new("bob", null, null, "Disconnected", null, null),
        ];
        Assert.Equal(users, RoundTrip(w => MessageCodec.Write(w, (IReadOnlyList<UserSession>)users),
            static (ref MessageReader r) => MessageCodec.ReadUserSessions(ref r),
            static (w, v) => MessageCodec.Write(w, (IReadOnlyList<UserSession>?)v)));

        Assert.Equal(new ServiceControlRequest("wuauserv", true), RoundTrip(
            w => MessageCodec.Write(w, new ServiceControlRequest("wuauserv", true)),
            static (ref MessageReader r) => MessageCodec.ReadServiceControl(ref r), MessageCodec.Write));
    }

    [Fact]
    public void Welcome_capabilities_are_appended_and_absent_from_an_older_collector()
    {
        var welcome = new WelcomeMessage(1, false, "child", 42, "windows", null, [new HistoryTier(TimeSpan.FromSeconds(1), 60)],
            true, true, CollectorCapabilities.ServiceControl | CollectorCapabilities.Restart);
        var decoded = RoundTrip(w => MessageCodec.Write(w, welcome), static (ref MessageReader r) => MessageCodec.ReadWelcome(ref r),
            MessageCodec.Write);
        Assert.Equal(welcome.Capabilities, decoded.Capabilities);

        var old = Decode(Without(w => MessageCodec.Write(w, welcome), sizeof(uint)),
            static (ref MessageReader r) => MessageCodec.ReadWelcome(ref r));
        Assert.Equal(CollectorCapabilities.None, old.Capabilities);
        Assert.True(old.AcceptsChanges);

        // Bits a newer collector may add are ignored.
        var future = Decode(Without(w => MessageCodec.Write(w, welcome with { Capabilities = (CollectorCapabilities)0xFF }), 0),
            static (ref MessageReader r) => MessageCodec.ReadWelcome(ref r));
        Assert.Equal(CollectorCapabilities.ServiceControl | CollectorCapabilities.Restart, future.Capabilities);
    }

    [Fact]
    public void Command_lines_are_appended_to_the_process_list()
    {
        var snapshot = new ProcessSnapshot(Time, ProcessFields.CpuTime,
        [
            new ProcessInfo(1, 0, 2, "a", "/bin/a", "root", "/bin/a", 1, 2, 3, 4, 5, 6, 7, "/bin/a --serve \"x y\""),
            new ProcessInfo(2, 1, 3, "b", null, null, "b", 1, 2, 3, 4, 5, 6, 7),
        ]);
        var decoded = RoundTrip(w => MessageCodec.Write(w, snapshot), static (ref MessageReader r) => MessageCodec.ReadProcesses(ref r),
            MessageCodec.Write);
        Assert.Equal(snapshot.Processes, decoded.Processes);
        Assert.Equal("/bin/a --serve \"x y\"", decoded.Processes[0].CommandLine);

        // An older collector: no command lines (and no unavailable fields, appended after them: count + 2 ints; no
        // extended values after those: count + 2 "none" flags; no cumulative counters: count + 2 "none" flags; and no
        // origins: count + 2 "none" flags).
        var appended = 4 + (4 + "/bin/a --serve \"x y\"".Length) + 4 + (4 + (2 * 4)) + (4 + 2) + (4 + 2) + (4 + 2);
        var old = Decode(Without(w => MessageCodec.Write(w, snapshot), appended),
            static (ref MessageReader r) => MessageCodec.ReadProcesses(ref r));
        Assert.All(old.Processes, static p => Assert.Null(p.CommandLine));
        Assert.Equal("a", old.Processes[0].Name);
    }

    [Fact]
    public void A_command_line_count_that_differs_from_the_list_is_rejected()
    {
        var snapshot = new ProcessSnapshot(Time, ProcessFields.CpuTime, [new ProcessInfo(1, 0, 2, "a", null, null, "a", 1, 2, 3, 4, 5, 6, 7)]);
        var payload = Without(w => MessageCodec.Write(w, snapshot), 0);
        // The command line count sits 31 bytes before the end (count, one null string, then the unavailable list:
        // count and one int, then the extended values, the cumulative counters and the origins: each a count and one
        // "none" flag).
        payload[^31] = 2;
        Assert.Throws<ProtocolException>(() => Decode(payload, static (ref MessageReader r) => MessageCodec.ReadProcesses(ref r)));

        // The same for the unavailable fields.
        payload = Without(w => MessageCodec.Write(w, snapshot), 0);
        payload[^23] = 2;
        Assert.Throws<ProtocolException>(() => Decode(payload, static (ref MessageReader r) => MessageCodec.ReadProcesses(ref r)));

        // And for the extended values.
        payload = Without(w => MessageCodec.Write(w, snapshot), 0);
        payload[^15] = 2;
        Assert.Throws<ProtocolException>(() => Decode(payload, static (ref MessageReader r) => MessageCodec.ReadProcesses(ref r)));

        // And for the cumulative counters.
        payload = Without(w => MessageCodec.Write(w, snapshot), 0);
        payload[^10] = 2;
        Assert.Throws<ProtocolException>(() => Decode(payload, static (ref MessageReader r) => MessageCodec.ReadProcesses(ref r)));

        // And for the origins.
        payload = Without(w => MessageCodec.Write(w, snapshot), 0);
        payload[^5] = 2;
        Assert.Throws<ProtocolException>(() => Decode(payload, static (ref MessageReader r) => MessageCodec.ReadProcesses(ref r)));
    }

    [Fact]
    public void Alert_severities_are_appended_and_default_to_warning_from_an_older_collector()
    {
        var critical = new AlertEvent("cpu", "CPU busy", TestProvider.Total, 97, Time, null, AlertSeverity.Critical);
        var warning = new AlertEvent("disk", "Disk", TestProvider.GpuPower, 5, Time, Time.AddMinutes(1));
        var message = new AlertsMessage(critical, [critical, warning]);
        var decoded = RoundTrip(w => MessageCodec.Write(w, message), static (ref MessageReader r) => MessageCodec.ReadAlerts(ref r),
            MessageCodec.Write);
        Assert.Equal(AlertSeverity.Critical, decoded.Changed!.Severity);
        Assert.Equal([critical, warning], decoded.Alerts);

        var old = Decode(Without(w => MessageCodec.Write(w, message), 3),
            static (ref MessageReader r) => MessageCodec.ReadAlerts(ref r));
        Assert.Equal(AlertSeverity.Warning, old.Changed!.Severity);
        Assert.All(old.Alerts, static a => Assert.Equal(AlertSeverity.Warning, a.Severity));

        var bad = Without(w => MessageCodec.Write(w, message), 0);
        bad[^1] = 9;
        Assert.Throws<ProtocolException>(() => Decode(bad, static (ref MessageReader r) => MessageCodec.ReadAlerts(ref r)));
    }

    [Fact]
    public void Undefined_incident_and_service_enums_are_rejected()
    {
        var payload = Without(w => MessageCodec.WriteOptionalIncident(w, SampleIncident()), 0);
        // bool, 16 id bytes, 10 time bytes, then the kind.
        payload[1 + 16 + 10] = 99;
        Assert.Throws<ProtocolException>(() => Decode(payload, static (ref MessageReader r) => MessageCodec.ReadOptionalIncident(ref r)));

        ServiceInfo[] services = [new("a", "a", null, ServiceState.Running, ServiceStartMode.Manual, null, null, null)];
        var list = Without(w => MessageCodec.Write(w, (IReadOnlyList<ServiceInfo>)services), 0);
        // bool, count, two strings (4 + 1 each), null description (4), then the state.
        list[1 + 4 + 5 + 5 + 4] = 42;
        Assert.Throws<ProtocolException>(() => Decode(list, static (ref MessageReader r) => MessageCodec.ReadServices(ref r)));
    }
}
