using Helm.Core.History;
using Helm.Core.Platform;
using Helm.Core.Processes;
using Helm.Core.Sensors;
using Helm.Ipc.Protocol;
using Helm.Runtime;

namespace Helm.Ipc.Tests;

/// <summary>Every message survives encode → decode with all fields, and re-encodes to the same bytes.</summary>
public sealed class CodecTests
{
    private static readonly DateTimeOffset Time = new(2026, 10, 10, 12, 30, 15, 123, TimeSpan.FromHours(2));

    /// <summary>Encodes, decodes, re-encodes; returns the decoded value and checks the bytes are stable.</summary>
    private static T RoundTrip<T>(MessageType type, Action<MessageWriter> write, PayloadDecoder<T> read,
        Action<MessageWriter, T> writeBack)
    {
        var writer = new MessageWriter();
        writer.Start(type, 7);
        write(writer);
        var bytes = writer.ToArray();
        Assert.Equal(bytes.Length - 4, BitConverter.ToInt32(bytes, 0));
        Assert.Equal((ushort)type, BitConverter.ToUInt16(bytes, 4));
        Assert.Equal(7u, BitConverter.ToUInt32(bytes, 6));

        var reader = new MessageReader(bytes.AsSpan(IpcProtocol.HeaderBytes));
        var value = read(ref reader);
        Assert.Equal(0, reader.Remaining);

        writer.Start(type, 7);
        writeBack(writer, value);
        Assert.Equal(bytes, writer.ToArray());
        return value;
    }

    private static T RoundTrip<T>(MessageType type, T value, Action<MessageWriter, T> write, PayloadDecoder<T> read) =>
        RoundTrip(type, w => write(w, value), read, write);

    [Fact]
    public void Hello_and_welcome_round_trip()
    {
        var hello = RoundTrip(MessageType.Hello, new HelloMessage(1, 3, "helm (pid 42) ünïcödé", HelloOptions.SubscribeProcesses),
            MessageCodec.Write, static (ref MessageReader r) => MessageCodec.ReadHello(ref r));
        Assert.Equal(new HelloMessage(1, 3, "helm (pid 42) ünïcödé", HelloOptions.SubscribeProcesses), hello);

        var welcome = new WelcomeMessage(1, true, "service", 4120, "windows",
            new RemoteHostInfo("ws", "Windows 11 Pro", "10.0.26200", Time), TestSession.Tiers, true, false);
        var decoded = RoundTrip(MessageType.Welcome, welcome, MessageCodec.Write,
            static (ref MessageReader r) => MessageCodec.ReadWelcome(ref r));
        Assert.Equal(welcome.Host, decoded.Host);
        Assert.Equal(welcome.Tiers, decoded.Tiers);
        Assert.Equal((welcome.Version, welcome.IsElevated, welcome.Role, welcome.ProcessId, welcome.PlatformName,
            welcome.HasProcessControl, welcome.AcceptsChanges), (decoded.Version, decoded.IsElevated, decoded.Role,
            decoded.ProcessId, decoded.PlatformName, decoded.HasProcessControl, decoded.AcceptsChanges));

        var noHost = RoundTrip(MessageType.Welcome, welcome with { Host = null, Tiers = [] }, MessageCodec.Write,
            static (ref MessageReader r) => MessageCodec.ReadWelcome(ref r));
        Assert.Null(noHost.Host);
        Assert.Empty(noHost.Tiers);
    }

    [Fact]
    public void Error_round_trips()
    {
        var error = RoundTrip(MessageType.Error, new ErrorMessage(IpcErrorCode.Busy, "full"), MessageCodec.Write,
            static (ref MessageReader r) => MessageCodec.ReadError(ref r));
        Assert.Equal(new ErrorMessage(IpcErrorCode.Busy, "full"), error);
    }

    [Fact]
    public void Catalog_round_trips_every_descriptor_field()
    {
        using var session = new TestSession(new ManualClock(Time));
        session.Run(1, TimeSpan.FromSeconds(1));
        var catalog = session.Latest.Catalog;

        var writer = new MessageWriter();
        writer.Start(MessageType.Catalog);
        MessageCodec.Write(writer, catalog);
        var bytes = writer.ToArray();
        var reader = new MessageReader(bytes.AsSpan(IpcProtocol.HeaderBytes));
        var decoded = MessageCodec.ReadCatalog(ref reader);

        Assert.Equal(catalog.Version, decoded.Version);
        Assert.Equal(catalog.Sensors.Count, decoded.Sensors.Count);
        for (var i = 0; i < catalog.Sensors.Count; i++)
        {
            var s = catalog.Sensors[i];
            Assert.Equal(new SensorData(s.Id.Value, s.Name, s.Kind, s.Role, s.Cost, s.Component.Value, s.Provider),
                decoded.Sensors[i]);
        }

        Assert.Equal(catalog.Components.Count, decoded.Components.Count);
        for (var i = 0; i < catalog.Components.Count; i++)
        {
            var c = catalog.Components[i];
            var d = decoded.Components[i];
            Assert.Equal((c.Id.Value, c.Kind, c.Name, c.Parent?.Value), (d.Id, d.Kind, d.Name, d.Parent));
            Assert.Equal(c.Properties.OrderBy(p => p.Key), d.Properties.OrderBy(p => p.Key));
        }

        // The DTO encodes to the same bytes as the catalog it came from.
        writer.Start(MessageType.Catalog);
        MessageCodec.Write(writer, decoded);
        Assert.Equal(bytes, writer.ToArray());
    }

    [Fact]
    public void Frame_round_trips_including_nan_and_infinity_bits()
    {
        double[] values = [1.5, double.NaN, -0.0, double.MaxValue, double.Epsilon];
        var frame = RoundTrip(MessageType.Frame, new FrameMessage(3, long.MaxValue, Time, values), MessageCodec.Write,
            static (ref MessageReader r) => MessageCodec.ReadFrame(ref r));
        Assert.Equal((3, long.MaxValue, Time), (frame.CatalogVersion, frame.Sequence, frame.Time));
        Assert.Equal(Time.Offset, frame.Time.Offset);
        Assert.Equal(values.Select(BitConverter.DoubleToInt64Bits), frame.Values.Select(BitConverter.DoubleToInt64Bits));
    }

    [Fact]
    public void Processes_round_trip()
    {
        var snapshot = new ProcessSnapshot(Time, ProcessFields.CpuTime | ProcessFields.IoBytes,
        [
            new ProcessInfo(4, 0, 1234, "System", null, null, "system", double.NaN, 1, 2, 300, 4000, double.NaN, 0),
            new ProcessInfo(9000, 4, 5678, "chrome.exe", @"C:\Program Files\chrome.exe", "me", "c:/program files/chrome.exe",
                12.5, ulong.MaxValue, 5, 30, 400, 1e6, 2e6),
            new ProcessInfo(1, 0, 99, "launchd", null, null, "launchd", double.NaN, 0, 0, 0, 0, double.NaN, double.NaN,
                null, ProcessFields.WorkingSet | ProcessFields.PrivateBytes | ProcessFields.ThreadCount),
        ]);
        var decoded = RoundTrip(MessageType.Processes, snapshot, MessageCodec.Write,
            static (ref MessageReader r) => MessageCodec.ReadProcesses(ref r));
        Assert.Equal(snapshot.Time, decoded.Time);
        Assert.Equal(snapshot.Fields, decoded.Fields);
        Assert.Equal(snapshot.Processes, decoded.Processes);
        Assert.Equal(330, decoded.ThreadCount);
        Assert.False(decoded.Processes[2].Has(ProcessFields.PrivateBytes));
    }

    [Fact]
    public void A_process_list_from_an_older_collector_without_unavailable_fields_still_decodes()
    {
        var snapshot = new ProcessSnapshot(Time, ProcessFields.CpuTime,
            [new ProcessInfo(4, 0, 1234, "System", null, null, "system", 1, 1, 2, 3, 4, double.NaN, 0, "cmd")]);
        var writer = new MessageWriter();
        writer.Start(MessageType.Processes);
        MessageCodec.Write(writer, snapshot);
        // Drop the appended unavailable list (count + one int), the extended values after it (count + one flag), the
        // cumulative counters after those (count + one flag) and the origins (count + one flag).
        var bytes = writer.ToArray().AsSpan(IpcProtocol.HeaderBytes);
        var reader = new MessageReader(bytes[..^(8 + 5 + 5 + 5)]);

        var decoded = MessageCodec.ReadProcesses(ref reader);

        Assert.Equal(snapshot.Processes, decoded.Processes);
    }

    [Fact]
    public void The_process_decoder_reuses_unchanged_records_and_strings()
    {
        static byte[] Encode(ProcessSnapshot snapshot)
        {
            var writer = new MessageWriter();
            writer.Start(MessageType.Processes);
            MessageCodec.Write(writer, snapshot);
            return writer.ToArray()[IpcProtocol.HeaderBytes..];
        }

        var processes = Enumerable.Range(0, 500).Select(static i => new ProcessInfo(100 + i, 4, 1000 + i, $"app{i}.exe",
            $@"C:\Program Files\Vendor\app{i}.exe", "user", $"c:/program files/vendor/app{i}.exe", 0, 4096, 2048, 3, 10,
            0, 0, $"\"C:/Vendor/app{i}.exe\" --flag ünï")).ToArray();
        var first = Encode(new ProcessSnapshot(Time, ProcessFields.CpuTime, processes));
        processes[7] = processes[7] with { CpuPercent = 12.5 };
        var second = Encode(new ProcessSnapshot(Time, ProcessFields.CpuTime, processes));
        var decoder = new ProcessListDecoder();

        var a = Read(decoder, first);
        var b = Read(decoder, second);

        Assert.Same(a.Processes[0], b.Processes[0]);
        Assert.NotSame(a.Processes[7], b.Processes[7]);
        Assert.Equal(12.5, b.Processes[7].CpuPercent);
        Assert.Same(a.Processes[7].Name, b.Processes[7].Name);
        Assert.Same(a.Processes[7].CommandLine, b.Processes[7].CommandLine);

        // Steady state: the list's array, the snapshot and one changed record; no strings.
        Read(decoder, second);
        var before = GC.GetAllocatedBytesForCurrentThread();
        Read(decoder, first);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.InRange(allocated, 1, (500 * 8) + 1024);

        static ProcessSnapshot Read(ProcessListDecoder decoder, byte[] payload)
        {
            var reader = new MessageReader(payload);
            return decoder.Read(ref reader);
        }
    }

    [Fact]
    public void Settings_modules_and_alerts_round_trip()
    {
        Assert.Equal("[collection]\nrun_mode = \"with_ui\"\n", RoundTrip(MessageType.Settings,
            "[collection]\nrun_mode = \"with_ui\"\n", MessageCodec.WriteSettings,
            static (ref MessageReader r) => MessageCodec.ReadSettings(ref r)));

        ModuleState[] modules =
        [
            new(new ModuleInfo("nvml", "NVIDIA GPUs", "Needs the driver.", false, true, "~14 MiB"), true, true, false, ["nvml", "nvml.slow"]),
            new(new ModuleInfo("cpu", "CPU", "Load."), false, false, true, []),
        ];
        var decodedModules = RoundTrip(MessageType.Modules, (IReadOnlyList<ModuleState>)modules, MessageCodec.Write,
            static (ref MessageReader r) => (IReadOnlyList<ModuleState>)MessageCodec.ReadModules(ref r));
        for (var i = 0; i < modules.Length; i++)
        {
            Assert.Equal(modules[i].Info, decodedModules[i].Info);
            Assert.Equal((modules[i].Enabled, modules[i].Loaded, modules[i].RestartPending),
                (decodedModules[i].Enabled, decodedModules[i].Loaded, decodedModules[i].RestartPending));
            Assert.Equal(modules[i].ProviderNames, decodedModules[i].ProviderNames);
        }

        var started = new AlertEvent("cpu-hot", "CPU hot", TestProvider.Total, 97.5, Time, null);
        var ended = started with { Ended = Time.AddMinutes(2) };
        var alerts = RoundTrip(MessageType.Alerts, new AlertsMessage(ended, [ended, started]), MessageCodec.Write,
            static (ref MessageReader r) => MessageCodec.ReadAlerts(ref r));
        Assert.Equal(ended, alerts.Changed);
        Assert.Equal([ended, started], alerts.Alerts);
        Assert.Null(RoundTrip(MessageType.Alerts, new AlertsMessage(null, []), MessageCodec.Write,
            static (ref MessageReader r) => MessageCodec.ReadAlerts(ref r)).Changed);
    }

    [Fact]
    public void History_requests_and_results_round_trip()
    {
        HistoryReadEntry[] entries =
        [
            new(TestProvider.Total, Time.AddHours(-1), Time, TimeSpan.FromSeconds(10), 400),
            new(TestProvider.Core(3), Time, Time, TimeSpan.Zero, 0),
        ];
        var decoded = RoundTrip(MessageType.HistoryRead, (IReadOnlyList<HistoryReadEntry>)entries, MessageCodec.Write,
            static (ref MessageReader r) => (IReadOnlyList<HistoryReadEntry>)MessageCodec.ReadHistoryRequest(ref r));
        Assert.Equal(entries, decoded);

        HistoryReadResult[] results =
        [
            new(true, [new HistoryPoint(Time, 1, 2, 3), new HistoryPoint(Time.AddSeconds(1), double.NaN, double.NaN, double.NaN)]),
            new(false, []),
        ];
        var decodedResults = RoundTrip(MessageType.HistoryRead, (IReadOnlyList<HistoryReadResult>)results,
            MessageCodec.Write, static (ref MessageReader r) => (IReadOnlyList<HistoryReadResult>)MessageCodec.ReadHistoryResults(ref r));
        Assert.Equal(results[0].Points, decodedResults[0].Points);
        Assert.Equal((true, false), (decodedResults[0].Contains, decodedResults[1].Contains));

        Assert.Equal(TestProvider.Total, RoundTrip(MessageType.HistoryRange, TestProvider.Total, MessageCodec.WriteSensor,
            static (ref MessageReader r) => MessageCodec.ReadSensor(ref r)));
        var range = new HistoryRangeResult((Time.AddDays(-1), Time));
        Assert.Equal(range, RoundTrip(MessageType.HistoryRange, range, MessageCodec.Write,
            static (ref MessageReader r) => MessageCodec.ReadHistoryRange(ref r)));
        Assert.Null(RoundTrip(MessageType.HistoryRange, new HistoryRangeResult(null), MessageCodec.Write,
            static (ref MessageReader r) => MessageCodec.ReadHistoryRange(ref r)).Range);
    }

    [Fact]
    public void Process_history_round_trips()
    {
        var top = new ProcessTopRequest(Time, 5);
        Assert.Equal(top, RoundTrip(MessageType.ProcessTop, top, MessageCodec.Write,
            static (ref MessageReader r) => MessageCodec.ReadProcessTopRequest(ref r)));
        ProcessHistoryEntry[] entries = [new("chrome", "Chrome", 12.5, double.NaN)];
        Assert.Equal(entries, RoundTrip(MessageType.ProcessTop, (IReadOnlyList<ProcessHistoryEntry>)entries, MessageCodec.Write,
            static (ref MessageReader r) => (IReadOnlyList<ProcessHistoryEntry>)MessageCodec.ReadProcessTop(ref r)));
        var read = new ProcessHistoryReadRequest("chrome", ProcessMetric.Memory, Time.AddHours(-2), Time, TimeSpan.FromMinutes(2), 60);
        Assert.Equal(read, RoundTrip(MessageType.ProcessHistoryRead, read, MessageCodec.Write,
            static (ref MessageReader r) => MessageCodec.ReadProcessHistoryRequest(ref r)));
    }

    [Fact]
    public void Statuses_statistics_usage_and_diagnostics_round_trip()
    {
        ProviderStatus[] statuses =
        [
            new("nvml", ProviderState.Faulted, 12, 3, "NVML_ERROR", 99, TimeSpan.FromTicks(1234), TimeSpan.FromTicks(999), ["no GPU", "driver 591"]),
            new("cpu", ProviderState.Active, 33, 0, null, 1, TimeSpan.Zero, TimeSpan.Zero, []),
        ];
        var decoded = RoundTrip(MessageType.ProviderStatuses, (IReadOnlyList<ProviderStatus>)statuses, MessageCodec.Write,
            static (ref MessageReader r) => (IReadOnlyList<ProviderStatus>)MessageCodec.ReadProviderStatuses(ref r));
        for (var i = 0; i < statuses.Length; i++)
        {
            Assert.Equal(statuses[i] with { Diagnostics = [] }, decoded[i] with { Diagnostics = [] });
            Assert.Equal(statuses[i].Diagnostics, decoded[i].Diagnostics);
        }

        var statistics = new SamplerStatistics(10, TimeSpan.FromMilliseconds(3), TimeSpan.FromMilliseconds(2), 4, 180, "sink failed");
        Assert.Equal(statistics, RoundTrip(MessageType.Statistics, statistics, MessageCodec.Write,
            static (ref MessageReader r) => MessageCodec.ReadStatistics(ref r)));
        var usage = new ResourceUsage(0.07, 20 << 20, 30 << 20, 32 << 20, TimeSpan.FromMilliseconds(3));
        Assert.Equal(usage, RoundTrip(MessageType.ResourceUsage, usage, MessageCodec.Write,
            static (ref MessageReader r) => MessageCodec.ReadResourceUsage(ref r)));
        Assert.Equal(["a", "", "ç"], RoundTrip(MessageType.Diagnostics, w => w.WriteStrings(["a", "", "ç"]),
            static (ref MessageReader r) => r.ReadStrings(), (w, v) => w.WriteStrings(v)));
    }

    [Fact]
    public void Changes_and_commands_round_trip()
    {
        var switches = new Dictionary<string, bool> { ["nvml"] = false, ["cpu"] = true };
        Assert.Equal(switches, RoundTrip(MessageType.ApplyModules, (IReadOnlyDictionary<string, bool>)switches,
            MessageCodec.Write, static (ref MessageReader r) => (IReadOnlyDictionary<string, bool>)MessageCodec.ReadModuleSwitches(ref r)));
        var moduleResult = RoundTrip(MessageType.ApplyModules, new ModuleApplyResult(true, ["restart"]), MessageCodec.Write,
            static (ref MessageReader r) => MessageCodec.ReadModuleApplyResult(ref r));
        Assert.True(moduleResult.RestartRecommended);
        Assert.Equal(["restart"], moduleResult.Messages);
        var settingsResult = RoundTrip(MessageType.ApplySettings, new SettingsApplyResult(["bad"], ["history.directory"]),
            MessageCodec.Write, static (ref MessageReader r) => MessageCodec.ReadSettingsApplyResult(ref r));
        Assert.Equal(["bad"], settingsResult.Errors);
        Assert.Equal(["history.directory"], settingsResult.RestartRequired);

        var action = new ProcessActionRequest(1234, 5678, ProcessPriority.BelowNormal);
        Assert.Equal(action, RoundTrip(MessageType.SetProcessPriority, action, MessageCodec.Write,
            static (ref MessageReader r) => MessageCodec.ReadProcessAction(ref r)));
        var actionResult = new ProcessActionResult(false, "Access denied.");
        Assert.Equal(actionResult, RoundTrip(MessageType.TerminateProcess, actionResult, MessageCodec.Write,
            static (ref MessageReader r) => MessageCodec.ReadProcessActionResult(ref r)));

        var request = new SensorRequestMessage(uint.MaxValue, TestProvider.OnDemand);
        Assert.Equal(request, RoundTrip(MessageType.RequestSensor, request, MessageCodec.Write,
            static (ref MessageReader r) => MessageCodec.ReadSensorRequest(ref r)));
        Assert.Equal(42u, RoundTrip(MessageType.ReleaseSensor, 42u, MessageCodec.WriteToken,
            static (ref MessageReader r) => MessageCodec.ReadToken(ref r)));
        Assert.True(RoundTrip(MessageType.SetInteractive, true, MessageCodec.WriteFlag,
            static (ref MessageReader r) => MessageCodec.ReadFlag(ref r)));
    }

    [Fact]
    public void Catalog_with_a_sensor_outside_its_component_is_rejected()
    {
        var catalog = new CatalogMessage(1, [new ComponentData("cpu", ComponentKind.Cpu, "CPU", null, [])],
            [new SensorData("gpu/load", "Load", SensorKind.Utilization, SensorRole.None, SensorCost.Low, "cpu", "p")]);
        var writer = new MessageWriter();
        writer.Start(MessageType.Catalog);
        MessageCodec.Write(writer, catalog);
        var bytes = writer.ToArray();
        Assert.Throws<ProtocolException>(() =>
        {
            var reader = new MessageReader(bytes.AsSpan(IpcProtocol.HeaderBytes));
            MessageCodec.ReadCatalog(ref reader);
        });
    }

    [Fact]
    public void Undefined_enum_values_and_huge_counts_are_rejected_before_allocating()
    {
        var writer = new MessageWriter();
        writer.Start(MessageType.Processes);
        writer.WriteTime(Time);
        writer.WriteInt32(0);
        writer.WriteInt32(int.MaxValue);
        var bytes = writer.ToArray();
        var error = Assert.Throws<ProtocolException>(() =>
        {
            var reader = new MessageReader(bytes.AsSpan(IpcProtocol.HeaderBytes));
            MessageCodec.ReadProcesses(ref reader);
        });
        Assert.Contains("outside", error.Message, StringComparison.Ordinal);

        writer.Start(MessageType.SetProcessPriority);
        writer.WriteInt32(1);
        writer.WriteInt64(2);
        writer.WriteByte(200);
        bytes = writer.ToArray();
        Assert.Throws<ProtocolException>(() =>
        {
            var reader = new MessageReader(bytes.AsSpan(IpcProtocol.HeaderBytes));
            MessageCodec.ReadProcessAction(ref reader);
        });
    }
}
