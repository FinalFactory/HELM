using Helm.Core.Diagnosis;
using Helm.Core.History;
using Helm.Core.Platform;
using Helm.Core.Processes;
using Helm.Core.Sensors;
using Helm.Core.SystemInfo;
using Helm.Runtime;
using Helm.Runtime.Settings;

namespace Helm.Ipc.Protocol;

/// <summary>
/// Hand-written encoding of every payload, one Write/Read pair per message (docs/collector.md lists the layouts).
/// Writers append to a <see cref="MessageWriter"/> after <see cref="MessageWriter.Start"/>; readers throw
/// <see cref="ProtocolException"/> for anything malformed, including values the domain types reject.
/// </summary>
public static partial class MessageCodec
{
    // Smallest encodings, so list counts can be checked against the remaining bytes before allocating.
    private const int StringMin = sizeof(int);
    private const int TimeBytes = sizeof(long) + sizeof(short);
    private const int PointBytes = TimeBytes + (3 * sizeof(double));
    private const int ComponentMin = StringMin + 1 + StringMin + StringMin + sizeof(int);
    private const int SensorMin = StringMin + StringMin + 1 + 2 + 1 + StringMin + StringMin;
    internal const int ProcessMinBytes = ProcessMin;

    private const int ProcessMin = 4 + 4 + 8 + StringMin + StringMin + StringMin + StringMin + 8 + 8 + 8 + 4 + 4 + 8 + 8;
    private const int AlertMin = StringMin + StringMin + StringMin + 8 + TimeBytes + 1;
    private const int ModuleMin = (StringMin * 3) + 1 + 1 + StringMin + 1 + 1 + 1 + sizeof(int);
    private const int StatusMin = StringMin + 1 + 4 + 4 + StringMin + 8 + 8 + 8 + sizeof(int);
    private const int IncidentMin = 16 + TimeBytes + 1 + 8 + StringMin + (3 * sizeof(int));
    private const int ProcessEntryMin = (2 * StringMin) + 16;
    private const int ServiceMin = (3 * StringMin) + 1 + 1 + 1 + StringMin + StringMin;
    private const int StartupMin = (3 * StringMin) + 1 + 1;
    private const int UserMin = (2 * StringMin) + 1 + StringMin + StringMin + 1;

    // ---- Handshake ---------------------------------------------------------------------------------------------

    public static void Write(MessageWriter writer, HelloMessage message)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(message);
        writer.WriteUInt32(IpcProtocol.Magic);
        writer.WriteUInt16(message.MinVersion);
        writer.WriteUInt16(message.MaxVersion);
        writer.WriteString(message.ClientName);
        writer.WriteUInt32((uint)message.Flags);
    }

    public static HelloMessage ReadHello(ref MessageReader reader)
    {
        if (reader.ReadUInt32() != IpcProtocol.Magic)
        {
            throw new ProtocolException("Not a HELM client (bad magic).");
        }

        var min = reader.ReadUInt16();
        var max = reader.ReadUInt16();
        if (min == 0 || max < min)
        {
            throw new ProtocolException($"Invalid version range {min}–{max}.");
        }

        var name = reader.ReadString();
        // Unknown flags from a newer client are ignored, not rejected.
        var flags = (HelloOptions)reader.ReadUInt32() & HelloOptions.SubscribeProcesses;
        return new HelloMessage(min, max, name, flags);
    }

    public static void Write(MessageWriter writer, WelcomeMessage message)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(message);
        writer.WriteUInt16(message.Version);
        writer.WriteBool(message.IsElevated);
        writer.WriteString(message.Role);
        writer.WriteInt32(message.ProcessId);
        writer.WriteString(message.PlatformName);
        writer.WriteBool(message.Host is not null);
        if (message.Host is { } host)
        {
            writer.WriteString(host.HostName);
            writer.WriteString(host.OsName);
            writer.WriteString(host.OsVersion);
            WriteOptionalTime(writer, host.BootTime);
        }

        WriteTiers(writer, message.Tiers);
        writer.WriteBool(message.HasProcessControl);
        writer.WriteBool(message.AcceptsChanges);
        // Appended after the version 1 fields: older clients ignore it.
        writer.WriteUInt32((uint)message.Capabilities);
    }

    public static WelcomeMessage ReadWelcome(ref MessageReader reader)
    {
        var version = reader.ReadUInt16();
        var elevated = reader.ReadBool();
        var role = reader.ReadString();
        var pid = reader.ReadInt32();
        var platform = reader.ReadString();
        RemoteHostInfo? host = null;
        if (reader.ReadBool())
        {
            host = new RemoteHostInfo(reader.ReadString(), reader.ReadString(), reader.ReadString(),
                ReadOptionalTime(ref reader));
        }

        var tiers = ReadTiers(ref reader);
        var processControl = reader.ReadBool();
        var acceptsChanges = reader.ReadBool();
        // An older collector ends here; unknown capability bits from a newer one are ignored.
        var capabilities = reader.Remaining >= sizeof(uint)
            ? (CollectorCapabilities)reader.ReadUInt32() & (CollectorCapabilities.ServiceControl | CollectorCapabilities.Restart)
            : CollectorCapabilities.None;
        return new WelcomeMessage(version, elevated, role, pid, platform, host, tiers, processControl, acceptsChanges,
            capabilities);
    }

    public static void Write(MessageWriter writer, ErrorMessage message)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(message);
        writer.WriteUInt16((ushort)message.Code);
        writer.WriteString(message.Message);
    }

    public static ErrorMessage ReadError(ref MessageReader reader)
    {
        // Unknown codes from a newer peer are kept as numbers: the message text is what users see.
        var code = (IpcErrorCode)reader.ReadUInt16();
        return new ErrorMessage(code, reader.ReadString());
    }

    // ---- Catalog and frames ------------------------------------------------------------------------------------

    public static void Write(MessageWriter writer, SensorCatalog catalog)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(catalog);
        writer.WriteInt32(catalog.Version);
        writer.WriteCount(catalog.Components.Count);
        foreach (var component in catalog.Components)
        {
            writer.WriteString(component.Id.Value);
            writer.WriteByte((byte)component.Kind);
            writer.WriteString(component.Name);
            writer.WriteString(component.Parent?.Value);
            writer.WriteCount(component.Properties.Count);
            foreach (var (key, value) in component.Properties)
            {
                writer.WriteString(key);
                writer.WriteString(value);
            }
        }

        writer.WriteCount(catalog.Sensors.Count);
        foreach (var sensor in catalog.Sensors)
        {
            writer.WriteString(sensor.Id.Value);
            writer.WriteString(sensor.Name);
            writer.WriteByte((byte)sensor.Kind);
            writer.WriteUInt16((ushort)sensor.Role);
            writer.WriteByte((byte)sensor.Cost);
            writer.WriteString(sensor.Component.Value);
            writer.WriteString(sensor.Provider);
        }
    }

    public static void Write(MessageWriter writer, CatalogMessage catalog)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(catalog);
        writer.WriteInt32(catalog.Version);
        writer.WriteCount(catalog.Components.Count);
        foreach (var component in catalog.Components)
        {
            writer.WriteString(component.Id);
            writer.WriteByte((byte)component.Kind);
            writer.WriteString(component.Name);
            writer.WriteString(component.Parent);
            writer.WriteCount(component.Properties.Count);
            foreach (var (key, value) in component.Properties)
            {
                writer.WriteString(key);
                writer.WriteString(value);
            }
        }

        writer.WriteCount(catalog.Sensors.Count);
        foreach (var sensor in catalog.Sensors)
        {
            writer.WriteString(sensor.Id);
            writer.WriteString(sensor.Name);
            writer.WriteByte((byte)sensor.Kind);
            writer.WriteUInt16((ushort)sensor.Role);
            writer.WriteByte((byte)sensor.Cost);
            writer.WriteString(sensor.Component);
            writer.WriteString(sensor.Provider);
        }
    }

    /// <summary>
    /// Reads a catalog and checks what the sensor model guarantees: unique ids, and every sensor id is
    /// <c>{component}/{key}</c> of its own component.
    /// </summary>
    public static CatalogMessage ReadCatalog(ref MessageReader reader)
    {
        var version = reader.ReadInt32();
        var componentCount = reader.ReadCount(ComponentMin);
        var components = new ComponentData[componentCount];
        var componentIds = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < componentCount; i++)
        {
            var id = reader.ReadId();
            var kind = reader.ReadEnum8<ComponentKind>();
            var name = reader.ReadString();
            var parent = reader.ReadNullableString();
            if (parent is not null && string.IsNullOrWhiteSpace(parent))
            {
                throw new ProtocolException("Empty parent id.");
            }

            var propertyCount = reader.ReadCount(2 * StringMin);
            var properties = new KeyValuePair<string, string>[propertyCount];
            var keys = new HashSet<string>(StringComparer.Ordinal);
            for (var p = 0; p < propertyCount; p++)
            {
                var key = reader.ReadString();
                if (!keys.Add(key))
                {
                    throw new ProtocolException($"Duplicate property '{key}'.");
                }

                properties[p] = new(key, reader.ReadString());
            }

            if (!componentIds.Add(id))
            {
                throw new ProtocolException($"Duplicate component '{id}'.");
            }

            components[i] = new ComponentData(id, kind, name, parent, properties);
        }

        var sensorCount = reader.ReadCount(SensorMin);
        var sensors = new SensorData[sensorCount];
        var sensorIds = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < sensorCount; i++)
        {
            var id = reader.ReadId();
            var name = reader.ReadString();
            var kind = reader.ReadEnum8<SensorKind>();
            var role = reader.ReadEnum16<SensorRole>();
            var cost = reader.ReadEnum8<SensorCost>();
            var component = reader.ReadId();
            var provider = reader.ReadString();
            if (id.Length <= component.Length + 1 || !id.StartsWith(component, StringComparison.Ordinal) ||
                id[component.Length] != '/' || string.IsNullOrWhiteSpace(id[(component.Length + 1)..]))
            {
                throw new ProtocolException($"Sensor id '{id}' is not below its component '{component}'.");
            }

            if (!sensorIds.Add(id))
            {
                throw new ProtocolException($"Duplicate sensor '{id}'.");
            }

            sensors[i] = new SensorData(id, name, kind, role, cost, component, provider);
        }

        return new CatalogMessage(version, components, sensors);
    }

    public static void WriteFrame(MessageWriter writer, int catalogVersion, long sequence, DateTimeOffset time,
        ReadOnlySpan<double> values)
    {
        ArgumentNullException.ThrowIfNull(writer);
        writer.WriteInt32(catalogVersion);
        writer.WriteInt64(sequence);
        writer.WriteTime(time);
        writer.WriteDoubles(values);
    }

    public static void Write(MessageWriter writer, FrameMessage frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        WriteFrame(writer, frame.CatalogVersion, frame.Sequence, frame.Time, frame.Values);
    }

    public static FrameMessage ReadFrame(ref MessageReader reader) =>
        new(reader.ReadInt32(), reader.ReadInt64(), reader.ReadTime(), reader.ReadDoubles());

    // ---- Processes ---------------------------------------------------------------------------------------------

    public static void Write(MessageWriter writer, ProcessSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(snapshot);
        writer.WriteTime(snapshot.Time);
        writer.WriteInt32((int)snapshot.Fields);
        writer.WriteCount(snapshot.Processes.Count);
        foreach (var p in snapshot.Processes)
        {
            writer.WriteInt32(p.ProcessId);
            writer.WriteInt32(p.ParentProcessId);
            writer.WriteInt64(p.StartTimeTicks);
            writer.WriteString(p.Name);
            writer.WriteString(p.ExecutablePath);
            writer.WriteString(p.UserName);
            writer.WriteString(p.GroupKey);
            writer.WriteDouble(p.CpuPercent);
            writer.WriteUInt64(p.WorkingSetBytes);
            writer.WriteUInt64(p.PrivateBytes);
            writer.WriteInt32(p.ThreadCount);
            writer.WriteInt32(p.HandleCount);
            writer.WriteDouble(p.IoReadRate);
            writer.WriteDouble(p.IoWriteRate);
        }

        // Appended after the version 1 fields, so older readers ignore it: one command line (or null) per process.
        writer.WriteCount(snapshot.Processes.Count);
        foreach (var p in snapshot.Processes)
        {
            writer.WriteString(p.CommandLine);
        }

        // Appended after the command lines: the fields that could not be read for each process.
        writer.WriteCount(snapshot.Processes.Count);
        foreach (var p in snapshot.Processes)
        {
            writer.WriteInt32((int)p.Unavailable);
        }

        // Appended after the unavailable fields: the Task-Manager-level values of each process, or none.
        writer.WriteCount(snapshot.Processes.Count);
        foreach (var p in snapshot.Processes)
        {
            writer.WriteBool(p.Extended is not null);
            if (p.Extended is { } extended)
            {
                WriteExtended(writer, extended);
            }
        }

        // Appended after the extended values: cumulative counters of each process with extended values (older
        // readers stop before this block; older writers do not send it, and the totals then stay 0).
        writer.WriteCount(snapshot.Processes.Count);
        foreach (var p in snapshot.Processes)
        {
            writer.WriteBool(p.Extended is not null);
            if (p.Extended is { } x)
            {
                writer.WriteUInt64(x.IoReadBytesTotal);
                writer.WriteUInt64(x.IoWriteBytesTotal);
                writer.WriteUInt64(x.IoOtherBytesTotal);
                writer.WriteUInt64(x.IoReadOperationsTotal);
                writer.WriteUInt64(x.IoWriteOperationsTotal);
                writer.WriteUInt64(x.IoOtherOperationsTotal);
                writer.WriteUInt64(x.PageFaultsTotal);
            }
        }

        // Appended after the cumulative counters: session user and services of each process with extended values.
        writer.WriteCount(snapshot.Processes.Count);
        foreach (var p in snapshot.Processes)
        {
            writer.WriteBool(p.Extended is not null);
            if (p.Extended is { } x)
            {
                writer.WriteString(x.SessionUserName);
                writer.WriteString(x.Services);
            }
        }
    }

    private static void WriteExtended(MessageWriter writer, ProcessExtendedInfo x)
    {
        writer.WriteTimeSpan(x.CpuTime);
        writer.WriteUInt64(x.PeakWorkingSetBytes);
        writer.WriteInt64(x.PrivateBytesDelta);
        writer.WriteInt64(x.WorkingSetDelta);
        writer.WriteDouble(x.PageFaultRate);
        writer.WriteUInt64(x.CommitBytes);
        writer.WriteUInt64(x.PagedPoolBytes);
        writer.WriteUInt64(x.NonPagedPoolBytes);
        writer.WriteInt32(x.BasePriority);
        writer.WriteInt32(x.SessionId);
        writer.WriteDouble(x.IoOtherRate);
        writer.WriteDouble(x.IoReadOperationRate);
        writer.WriteDouble(x.IoWriteOperationRate);
        writer.WriteDouble(x.IoOtherOperationRate);
        writer.WriteByte((byte)x.Status);
        writer.WriteInt32(x.GdiObjects);
        writer.WriteInt32(x.UserObjects);
        writer.WriteDouble(x.GpuPercent);
        writer.WriteString(x.GpuEngine);
        writer.WriteUInt64(x.GpuDedicatedBytes);
        writer.WriteUInt64(x.GpuSharedBytes);
        writer.WriteDouble(x.NetworkReceiveRate);
        writer.WriteDouble(x.NetworkSendRate);
        WriteOptionalBool(writer, x.IsElevated);
        writer.WriteByte((byte)x.Architecture);
        writer.WriteString(x.Description);
    }

    /// <summary>
    /// Reads what <see cref="WriteExtended"/> wrote into <paramref name="values"/>; strings equal to the previous
    /// record's are reused, so an unchanged process allocates nothing.
    /// </summary>
    internal static void ReadExtended(ref MessageReader reader, ref ProcessExtendedValues values, ProcessExtendedInfo? previous)
    {
        values.CpuTime = reader.ReadTimeSpan();
        values.PeakWorkingSetBytes = reader.ReadUInt64();
        values.PrivateBytesDelta = reader.ReadInt64();
        values.WorkingSetDelta = reader.ReadInt64();
        values.PageFaultRate = reader.ReadDouble();
        values.CommitBytes = reader.ReadUInt64();
        values.PagedPoolBytes = reader.ReadUInt64();
        values.NonPagedPoolBytes = reader.ReadUInt64();
        values.BasePriority = reader.ReadInt32();
        values.SessionId = reader.ReadInt32();
        values.IoOtherRate = reader.ReadDouble();
        values.IoReadOperationRate = reader.ReadDouble();
        values.IoWriteOperationRate = reader.ReadDouble();
        values.IoOtherOperationRate = reader.ReadDouble();
        values.Status = reader.ReadEnum8<ProcessStatus>();
        values.GdiObjects = reader.ReadInt32();
        values.UserObjects = reader.ReadInt32();
        values.GpuPercent = reader.ReadDouble();
        values.GpuEngine = reader.ReadNullableString(previous?.GpuEngine);
        values.GpuDedicatedBytes = reader.ReadUInt64();
        values.GpuSharedBytes = reader.ReadUInt64();
        values.NetworkReceiveRate = reader.ReadDouble();
        values.NetworkSendRate = reader.ReadDouble();
        values.IsElevated = ReadOptionalBool(ref reader);
        values.Architecture = reader.ReadEnum8<ProcessArchitecture>();
        values.Description = reader.ReadNullableString(previous?.Description);
    }

    /// <summary>Decodes one process list. A receiver of many lists keeps a <see cref="ProcessListDecoder"/> instead.</summary>
    public static ProcessSnapshot ReadProcesses(ref MessageReader reader) => new ProcessListDecoder().Read(ref reader);

    // ---- Settings, modules, alerts -----------------------------------------------------------------------------

    public static void WriteSettings(MessageWriter writer, string toml)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(toml);
        writer.WriteString(toml);
    }

    public static string ReadSettings(ref MessageReader reader) => reader.ReadString();

    public static void Write(MessageWriter writer, IReadOnlyList<ModuleState> modules)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(modules);
        writer.WriteCount(modules.Count);
        foreach (var module in modules)
        {
            var info = module.Info;
            writer.WriteString(info.Id);
            writer.WriteString(info.Name);
            writer.WriteString(info.Description);
            writer.WriteBool(info.DefaultEnabled);
            writer.WriteBool(info.RequiresRestartToUnload);
            writer.WriteString(info.Cost);
            writer.WriteBool(module.Enabled);
            writer.WriteBool(module.Loaded);
            writer.WriteBool(module.RestartPending);
            writer.WriteStrings(module.ProviderNames.ToArray());
        }
    }

    public static ModuleState[] ReadModules(ref MessageReader reader)
    {
        var count = reader.ReadCount(ModuleMin);
        var modules = new ModuleState[count];
        for (var i = 0; i < count; i++)
        {
            var info = new ModuleInfo(reader.ReadId(), reader.ReadString(), reader.ReadString(), reader.ReadBool(),
                reader.ReadBool(), reader.ReadNullableString());
            modules[i] = new ModuleState(info, reader.ReadBool(), reader.ReadBool(), reader.ReadBool(), reader.ReadStrings());
        }

        return modules;
    }

    public static void Write(MessageWriter writer, AlertsMessage message)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(message);
        writer.WriteBool(message.Changed is not null);
        if (message.Changed is { } changed)
        {
            WriteAlert(writer, changed);
        }

        writer.WriteCount(message.Alerts.Count);
        foreach (var alert in message.Alerts)
        {
            WriteAlert(writer, alert);
        }

        // Appended after the version 1 fields: a severity byte for the changed alert (when present), then per alert.
        if (message.Changed is { } changedAlert)
        {
            writer.WriteByte((byte)changedAlert.Severity);
        }

        foreach (var alert in message.Alerts)
        {
            writer.WriteByte((byte)alert.Severity);
        }
    }

    public static AlertsMessage ReadAlerts(ref MessageReader reader)
    {
        var changed = reader.ReadBool() ? ReadAlert(ref reader) : null;
        var count = reader.ReadCount(AlertMin);
        var alerts = new AlertEvent[count];
        for (var i = 0; i < count; i++)
        {
            alerts[i] = ReadAlert(ref reader);
        }

        if (reader.Remaining > 0)
        {
            if (changed is not null)
            {
                changed = changed with { Severity = ReadSeverity(ref reader) };
            }

            for (var i = 0; i < count; i++)
            {
                alerts[i] = alerts[i] with { Severity = ReadSeverity(ref reader) };
            }
        }

        return new AlertsMessage(changed, alerts);
    }

    // ---- History -----------------------------------------------------------------------------------------------

    public static void Write(MessageWriter writer, IReadOnlyList<HistoryReadEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(entries);
        writer.WriteCount(entries.Count);
        foreach (var entry in entries)
        {
            writer.WriteString(entry.Sensor.Value);
            writer.WriteTime(entry.Oldest);
            writer.WriteTime(entry.Newest);
            writer.WriteTimeSpan(entry.Resolution);
            writer.WriteInt32(entry.MaxPoints);
        }
    }

    /// <summary>Reads a history batch; the total of all <see cref="HistoryReadEntry.MaxPoints"/> is capped.</summary>
    public static HistoryReadEntry[] ReadHistoryRequest(ref MessageReader reader)
    {
        var count = reader.ReadCount(StringMin + TimeBytes + TimeBytes + 8 + 4, 4096);
        var entries = new HistoryReadEntry[count];
        for (var i = 0; i < count; i++)
        {
            var sensor = new SensorId(reader.ReadId());
            var oldest = reader.ReadTime();
            var newest = reader.ReadTime();
            var resolution = reader.ReadTimeSpan();
            // A well-formed request may still ask for more than the collector answers in one reply
            // (IpcProtocol.MaxHistoryPointsPerRequest); the server refuses that with an error reply.
            var max = reader.ReadInt32(0, IpcProtocol.MaxListItems);
            entries[i] = new HistoryReadEntry(sensor, oldest, newest, resolution, max);
        }

        return entries;
    }

    public static void Write(MessageWriter writer, IReadOnlyList<HistoryReadResult> results)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(results);
        writer.WriteCount(results.Count);
        foreach (var result in results)
        {
            writer.WriteBool(result.Contains);
            WritePoints(writer, result.Points);
        }
    }

    public static HistoryReadResult[] ReadHistoryResults(ref MessageReader reader)
    {
        var count = reader.ReadCount(1 + sizeof(int));
        var results = new HistoryReadResult[count];
        for (var i = 0; i < count; i++)
        {
            results[i] = new HistoryReadResult(reader.ReadBool(), ReadPoints(ref reader));
        }

        return results;
    }

    public static void WritePoints(MessageWriter writer, ReadOnlySpan<HistoryPoint> points)
    {
        ArgumentNullException.ThrowIfNull(writer);
        writer.WriteCount(points.Length);
        foreach (var point in points)
        {
            writer.WriteTime(point.Time);
            writer.WriteDouble(point.Min);
            writer.WriteDouble(point.Average);
            writer.WriteDouble(point.Max);
        }
    }

    public static HistoryPoint[] ReadPoints(ref MessageReader reader)
    {
        var count = reader.ReadCount(PointBytes);
        var points = new HistoryPoint[count];
        for (var i = 0; i < count; i++)
        {
            points[i] = new HistoryPoint(reader.ReadTime(), reader.ReadDouble(), reader.ReadDouble(), reader.ReadDouble());
        }

        return points;
    }

    public static void WriteSensor(MessageWriter writer, SensorId sensor)
    {
        ArgumentNullException.ThrowIfNull(writer);
        writer.WriteString(sensor.Value);
    }

    public static SensorId ReadSensor(ref MessageReader reader) => new(reader.ReadId());

    public static void Write(MessageWriter writer, HistoryRangeResult result)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(result);
        writer.WriteBool(result.Range is not null);
        if (result.Range is { } range)
        {
            writer.WriteTime(range.Oldest);
            writer.WriteTime(range.Newest);
        }
    }

    public static HistoryRangeResult ReadHistoryRange(ref MessageReader reader) =>
        new(reader.ReadBool() ? (reader.ReadTime(), reader.ReadTime()) : null);

    // ---- Process history ---------------------------------------------------------------------------------------

    public static void Write(MessageWriter writer, ProcessTopRequest request)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(request);
        writer.WriteTime(request.Moment);
        writer.WriteInt32(request.Count);
    }

    public static ProcessTopRequest ReadProcessTopRequest(ref MessageReader reader) =>
        new(reader.ReadTime(), reader.ReadInt32(0, 10_000));

    public static void Write(MessageWriter writer, IReadOnlyList<ProcessHistoryEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(entries);
        writer.WriteCount(entries.Count);
        foreach (var entry in entries)
        {
            writer.WriteString(entry.GroupKey);
            writer.WriteString(entry.Name);
            writer.WriteDouble(entry.CpuPercent);
            writer.WriteDouble(entry.MemoryBytes);
        }
    }

    public static ProcessHistoryEntry[] ReadProcessTop(ref MessageReader reader)
    {
        var count = reader.ReadCount(ProcessEntryMin);
        var entries = new ProcessHistoryEntry[count];
        for (var i = 0; i < count; i++)
        {
            entries[i] = new ProcessHistoryEntry(reader.ReadString(), reader.ReadString(), reader.ReadDouble(),
                reader.ReadDouble());
        }

        return entries;
    }

    public static void Write(MessageWriter writer, ProcessHistoryReadRequest request)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(request);
        writer.WriteString(request.GroupKey);
        writer.WriteByte((byte)request.Metric);
        writer.WriteTime(request.Oldest);
        writer.WriteTime(request.Newest);
        writer.WriteTimeSpan(request.Resolution);
        writer.WriteInt32(request.MaxPoints);
    }

    public static ProcessHistoryReadRequest ReadProcessHistoryRequest(ref MessageReader reader) =>
        new(reader.ReadString(), reader.ReadEnum8<ProcessMetric>(), reader.ReadTime(), reader.ReadTime(),
            reader.ReadTimeSpan(), reader.ReadInt32(0, IpcProtocol.MaxListItems));

    // ---- Status and self-accounting ----------------------------------------------------------------------------

    public static void Write(MessageWriter writer, IReadOnlyList<ProviderStatus> statuses)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(statuses);
        writer.WriteCount(statuses.Count);
        foreach (var s in statuses)
        {
            writer.WriteString(s.Name);
            writer.WriteByte((byte)s.State);
            writer.WriteInt32(s.SensorCount);
            writer.WriteInt32(s.ConsecutiveFailures);
            writer.WriteString(s.LastError);
            writer.WriteInt64(s.SampleCount);
            writer.WriteTimeSpan(s.LastSampleDuration);
            writer.WriteTimeSpan(s.AverageSampleDuration);
            writer.WriteStrings(s.Diagnostics.ToArray());
        }
    }

    public static ProviderStatus[] ReadProviderStatuses(ref MessageReader reader)
    {
        var count = reader.ReadCount(StatusMin);
        var statuses = new ProviderStatus[count];
        for (var i = 0; i < count; i++)
        {
            statuses[i] = new ProviderStatus(reader.ReadString(), reader.ReadEnum8<ProviderState>(), reader.ReadInt32(),
                reader.ReadInt32(), reader.ReadNullableString(), reader.ReadInt64(), reader.ReadTimeSpan(),
                reader.ReadTimeSpan(), reader.ReadStrings());
        }

        return statuses;
    }

    public static void Write(MessageWriter writer, SamplerStatistics statistics)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(statistics);
        writer.WriteInt64(statistics.TickCount);
        writer.WriteTimeSpan(statistics.LastTickDuration);
        writer.WriteTimeSpan(statistics.AverageTickDuration);
        writer.WriteInt32(statistics.CatalogVersion);
        writer.WriteInt32(statistics.SensorCount);
        writer.WriteString(statistics.LastSinkError);
    }

    public static SamplerStatistics ReadStatistics(ref MessageReader reader) =>
        new(reader.ReadInt64(), reader.ReadTimeSpan(), reader.ReadTimeSpan(), reader.ReadInt32(), reader.ReadInt32(),
            reader.ReadNullableString());

    public static void Write(MessageWriter writer, ResourceUsage usage)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(usage);
        writer.WriteDouble(usage.CpuPercentOfOneCore);
        writer.WriteUInt64(usage.PrivateBytes);
        writer.WriteUInt64(usage.WorkingSetBytes);
        writer.WriteUInt64(usage.HistoryFileBytes);
        writer.WriteTimeSpan(usage.AverageTick);
    }

    public static ResourceUsage ReadResourceUsage(ref MessageReader reader) =>
        new(reader.ReadDouble(), reader.ReadUInt64(), reader.ReadUInt64(), reader.ReadUInt64(), reader.ReadTimeSpan());

    // ---- Changes -----------------------------------------------------------------------------------------------

    public static void Write(MessageWriter writer, IReadOnlyDictionary<string, bool> enabled)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(enabled);
        writer.WriteCount(enabled.Count);
        foreach (var (id, on) in enabled)
        {
            writer.WriteString(id);
            writer.WriteBool(on);
        }
    }

    public static Dictionary<string, bool> ReadModuleSwitches(ref MessageReader reader)
    {
        var count = reader.ReadCount(StringMin + 1, 4096);
        var enabled = new Dictionary<string, bool>(count, StringComparer.Ordinal);
        for (var i = 0; i < count; i++)
        {
            var id = reader.ReadId();
            if (!enabled.TryAdd(id, reader.ReadBool()))
            {
                throw new ProtocolException($"Duplicate module '{id}'.");
            }
        }

        return enabled;
    }

    public static void Write(MessageWriter writer, ModuleApplyResult result)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(result);
        writer.WriteBool(result.RestartRecommended);
        writer.WriteStrings(result.Messages.ToArray());
    }

    public static ModuleApplyResult ReadModuleApplyResult(ref MessageReader reader) =>
        new(reader.ReadBool(), reader.ReadStrings());

    public static void Write(MessageWriter writer, SettingsApplyResult result)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(result);
        writer.WriteStrings(result.Errors.ToArray());
        writer.WriteStrings(result.RestartRequired.ToArray());
    }

    public static SettingsApplyResult ReadSettingsApplyResult(ref MessageReader reader) =>
        new(reader.ReadStrings(), reader.ReadStrings());

    public static void Write(MessageWriter writer, ProcessActionRequest request)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(request);
        writer.WriteInt32(request.ProcessId);
        writer.WriteInt64(request.StartTimeTicks);
        writer.WriteByte((byte)request.Priority);
    }

    public static ProcessActionRequest ReadProcessAction(ref MessageReader reader) =>
        new(reader.ReadInt32(), reader.ReadInt64(), reader.ReadEnum8<ProcessPriority>());

    public static void Write(MessageWriter writer, ProcessActionResult result)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(result);
        writer.WriteBool(result.Succeeded);
        writer.WriteString(result.Failure);
    }

    public static ProcessActionResult ReadProcessActionResult(ref MessageReader reader) =>
        new(reader.ReadBool(), reader.ReadNullableString());

    // ---- Incidents ---------------------------------------------------------------------------------------------

    public static void Write(MessageWriter writer, IncidentsMessage message)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(message);
        WriteOptionalIncident(writer, message.Changed);
        writer.WriteCount(message.Incidents.Count);
        foreach (var incident in message.Incidents)
        {
            WriteIncident(writer, incident);
        }
    }

    public static IncidentsMessage ReadIncidents(ref MessageReader reader)
    {
        var changed = ReadOptionalIncident(ref reader);
        var count = reader.ReadCount(IncidentMin, 10_000);
        var incidents = new Incident[count];
        for (var i = 0; i < count; i++)
        {
            incidents[i] = ReadIncident(ref reader);
        }

        return new IncidentsMessage(changed, incidents);
    }

    /// <summary>An incident or none (the reply to <see cref="MessageType.MarkSlowNow"/>).</summary>
    public static void WriteOptionalIncident(MessageWriter writer, Incident? incident)
    {
        ArgumentNullException.ThrowIfNull(writer);
        writer.WriteBool(incident is not null);
        if (incident is not null)
        {
            WriteIncident(writer, incident);
        }
    }

    public static Incident? ReadOptionalIncident(ref MessageReader reader) =>
        reader.ReadBool() ? ReadIncident(ref reader) : null;

    private static void WriteIncident(MessageWriter writer, Incident incident)
    {
        Span<byte> id = stackalloc byte[16];
        incident.Id.TryWriteBytes(id);
        foreach (var b in id)
        {
            writer.WriteByte(b);
        }

        writer.WriteTime(incident.Time);
        writer.WriteByte((byte)incident.Kind);
        writer.WriteTimeSpan(incident.Duration);
        writer.WriteString(incident.Summary);
        writer.WriteStrings(incident.Evidence.ToArray());
        writer.WriteStrings(incident.Limitations.ToArray());
        Write(writer, incident.TopProcesses);
    }

    private static Incident ReadIncident(ref MessageReader reader)
    {
        Span<byte> id = stackalloc byte[16];
        for (var i = 0; i < id.Length; i++)
        {
            id[i] = reader.ReadByte();
        }

        var time = reader.ReadTime();
        var kind = reader.ReadEnum8<IncidentKind>();
        var duration = reader.ReadTimeSpan();
        if (duration < TimeSpan.Zero)
        {
            throw new ProtocolException("Negative incident duration.");
        }

        return new Incident(new Guid(id), time, kind, duration, reader.ReadString(), reader.ReadStrings(),
            reader.ReadStrings(), ReadProcessTop(ref reader));
    }

    // ---- System lists ------------------------------------------------------------------------------------------

    /// <summary>Services, or null when the platform cannot list them.</summary>
    public static void Write(MessageWriter writer, IReadOnlyList<ServiceInfo>? services)
    {
        ArgumentNullException.ThrowIfNull(writer);
        writer.WriteBool(services is not null);
        if (services is null)
        {
            return;
        }

        writer.WriteCount(services.Count);
        foreach (var service in services)
        {
            writer.WriteString(service.Name);
            writer.WriteString(service.DisplayName);
            writer.WriteString(service.Description);
            writer.WriteByte((byte)service.State);
            writer.WriteByte((byte)service.StartMode);
            WriteOptionalInt(writer, service.ProcessId);
            writer.WriteString(service.Account);
            writer.WriteString(service.ExecutablePath);
        }
    }

    public static ServiceInfo[]? ReadServices(ref MessageReader reader)
    {
        if (!reader.ReadBool())
        {
            return null;
        }

        var count = reader.ReadCount(ServiceMin);
        var services = new ServiceInfo[count];
        for (var i = 0; i < count; i++)
        {
            services[i] = new ServiceInfo(reader.ReadString(), reader.ReadString(), reader.ReadNullableString(),
                reader.ReadEnum8<ServiceState>(), reader.ReadEnum8<ServiceStartMode>(), ReadOptionalInt(ref reader),
                reader.ReadNullableString(), reader.ReadNullableString());
        }

        return services;
    }

    /// <summary>Startup items, or null when the platform cannot list them.</summary>
    public static void Write(MessageWriter writer, IReadOnlyList<StartupItem>? items)
    {
        ArgumentNullException.ThrowIfNull(writer);
        writer.WriteBool(items is not null);
        if (items is null)
        {
            return;
        }

        writer.WriteCount(items.Count);
        foreach (var item in items)
        {
            writer.WriteString(item.Name);
            writer.WriteString(item.Command);
            writer.WriteString(item.Location);
            writer.WriteByte((byte)item.Scope);
            writer.WriteBool(item.Enabled);
        }
    }

    public static StartupItem[]? ReadStartupItems(ref MessageReader reader)
    {
        if (!reader.ReadBool())
        {
            return null;
        }

        var count = reader.ReadCount(StartupMin);
        var items = new StartupItem[count];
        for (var i = 0; i < count; i++)
        {
            items[i] = new StartupItem(reader.ReadString(), reader.ReadString(), reader.ReadString(),
                reader.ReadEnum8<StartupScope>(), reader.ReadBool());
        }

        return items;
    }

    /// <summary>User sessions, or null when the platform cannot list them.</summary>
    public static void Write(MessageWriter writer, IReadOnlyList<UserSession>? sessions)
    {
        ArgumentNullException.ThrowIfNull(writer);
        writer.WriteBool(sessions is not null);
        if (sessions is null)
        {
            return;
        }

        writer.WriteCount(sessions.Count);
        foreach (var session in sessions)
        {
            writer.WriteString(session.UserName);
            writer.WriteString(session.Domain);
            WriteOptionalInt(writer, session.SessionId);
            writer.WriteString(session.State);
            writer.WriteString(session.Terminal);
            WriteOptionalTime(writer, session.LogonTime);
        }
    }

    public static UserSession[]? ReadUserSessions(ref MessageReader reader)
    {
        if (!reader.ReadBool())
        {
            return null;
        }

        var count = reader.ReadCount(UserMin);
        var sessions = new UserSession[count];
        for (var i = 0; i < count; i++)
        {
            sessions[i] = new UserSession(reader.ReadString(), reader.ReadNullableString(), ReadOptionalInt(ref reader),
                reader.ReadString(), reader.ReadNullableString(), ReadOptionalTime(ref reader));
        }

        return sessions;
    }

    public static void Write(MessageWriter writer, ServiceControlRequest request)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(request);
        writer.WriteString(request.Name);
        writer.WriteBool(request.Start);
    }

    public static ServiceControlRequest ReadServiceControl(ref MessageReader reader) =>
        new(reader.ReadId(), reader.ReadBool());

    // ---- Commands ----------------------------------------------------------------------------------------------

    public static void Write(MessageWriter writer, SensorRequestMessage message)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(message);
        writer.WriteUInt32(message.Token);
        writer.WriteString(message.Sensor.Value);
    }

    public static SensorRequestMessage ReadSensorRequest(ref MessageReader reader) =>
        new(reader.ReadUInt32(), new SensorId(reader.ReadId()));

    public static void WriteToken(MessageWriter writer, uint token)
    {
        ArgumentNullException.ThrowIfNull(writer);
        writer.WriteUInt32(token);
    }

    public static uint ReadToken(ref MessageReader reader) => reader.ReadUInt32();

    public static void WriteFlag(MessageWriter writer, bool value)
    {
        ArgumentNullException.ThrowIfNull(writer);
        writer.WriteBool(value);
    }

    public static bool ReadFlag(ref MessageReader reader) => reader.ReadBool();

    // ---- Shared pieces -----------------------------------------------------------------------------------------

    private static void WriteAlert(MessageWriter writer, AlertEvent alert)
    {
        writer.WriteString(alert.RuleId);
        writer.WriteString(alert.RuleName);
        writer.WriteString(alert.Sensor.Value);
        writer.WriteDouble(alert.Value);
        writer.WriteTime(alert.Started);
        WriteOptionalTime(writer, alert.Ended);
    }

    private static AlertEvent ReadAlert(ref MessageReader reader) =>
        new(reader.ReadString(), reader.ReadString(), new SensorId(reader.ReadId()), reader.ReadDouble(), reader.ReadTime(),
            ReadOptionalTime(ref reader));

    private static AlertSeverity ReadSeverity(ref MessageReader reader)
    {
        var severity = (AlertSeverity)reader.ReadByte();
        return Enum.IsDefined(severity) ? severity : throw new ProtocolException($"Undefined alert severity {(int)severity}.");
    }

    private static void WriteOptionalInt(MessageWriter writer, int? value)
    {
        writer.WriteBool(value is not null);
        if (value is { } v)
        {
            writer.WriteInt32(v);
        }
    }

    private static int? ReadOptionalInt(ref MessageReader reader) => reader.ReadBool() ? reader.ReadInt32() : null;

    /// <summary>0 = unknown, 1 = false, 2 = true.</summary>
    private static void WriteOptionalBool(MessageWriter writer, bool? value) =>
        writer.WriteByte(value switch { null => 0, false => 1, true => 2 });

    private static bool? ReadOptionalBool(ref MessageReader reader) => reader.ReadByte() switch
    {
        0 => null,
        1 => false,
        2 => true,
        var other => throw new ProtocolException($"Invalid optional flag {other}."),
    };

    private static void WriteOptionalTime(MessageWriter writer, DateTimeOffset? time)
    {
        writer.WriteBool(time is not null);
        if (time is { } value)
        {
            writer.WriteTime(value);
        }
    }

    private static DateTimeOffset? ReadOptionalTime(ref MessageReader reader) => reader.ReadBool() ? reader.ReadTime() : null;
}
