using Helm.Core.Processes;

namespace Helm.Ipc.Protocol;

/// <summary>
/// Decodes <see cref="MessageType.Processes"/> payloads and reuses what did not change since the previous list: the
/// strings of a process (name, path, user, group, command line never change for one pid and start time) and the
/// whole <see cref="ProcessInfo"/> when none of its values changed. Most processes are idle between two lists, so a
/// steady stream of lists allocates little more than the new list's array.
/// </summary>
/// <remarks>One instance per connection; one thread at a time (the receive loop).</remarks>
internal sealed class ProcessListDecoder
{
    private const ProcessFields KnownFields = ProcessFields.ParentProcessId | ProcessFields.StartTime |
        ProcessFields.CpuTime | ProcessFields.WorkingSet | ProcessFields.PrivateBytes | ProcessFields.ThreadCount |
        ProcessFields.HandleCount | ProcessFields.IoBytes | ProcessFields.PeakWorkingSet | ProcessFields.PageFaults |
        ProcessFields.CommitBytes | ProcessFields.PoolBytes | ProcessFields.BasePriority | ProcessFields.SessionId |
        ProcessFields.IoOther | ProcessFields.IoOperations | ProcessFields.Status | ProcessFields.GuiObjects |
        ProcessFields.Gpu | ProcessFields.Network;

    private Dictionary<(int Pid, long Start), ProcessInfo> _previous = [];
    private Dictionary<(int Pid, long Start), ProcessInfo> _current = [];
    private Row[] _rows = [];

    /// <summary>Decodes one process list (see <see cref="MessageCodec.Write(MessageWriter, ProcessSnapshot)"/>).</summary>
    /// <exception cref="ProtocolException">The payload is malformed.</exception>
    public ProcessSnapshot Read(ref MessageReader reader)
    {
        var time = reader.ReadTime();
        var fields = (ProcessFields)reader.ReadInt32() & KnownFields;
        var count = reader.ReadCount(MessageCodec.ProcessMinBytes);
        if (_rows.Length < count)
        {
            _rows = new Row[Math.Max(count, _rows.Length * 2)];
        }

        var rows = _rows.AsSpan(0, count);
        for (var i = 0; i < count; i++)
        {
            ref var row = ref rows[i];
            row.ProcessId = reader.ReadInt32();
            row.ParentProcessId = reader.ReadInt32();
            row.StartTimeTicks = reader.ReadInt64();
            _previous.TryGetValue((row.ProcessId, row.StartTimeTicks), out row.Previous);
            var previous = row.Previous;
            row.Name = reader.ReadString(previous?.Name);
            row.ExecutablePath = reader.ReadNullableString(previous?.ExecutablePath);
            row.UserName = reader.ReadNullableString(previous?.UserName);
            row.GroupKey = reader.ReadString(previous?.GroupKey);
            row.CpuPercent = reader.ReadDouble();
            row.WorkingSetBytes = reader.ReadUInt64();
            row.PrivateBytes = reader.ReadUInt64();
            row.ThreadCount = reader.ReadInt32();
            row.HandleCount = reader.ReadInt32();
            row.IoReadRate = reader.ReadDouble();
            row.IoWriteRate = reader.ReadDouble();
            row.CommandLine = null;
            row.Unavailable = ProcessFields.None;
            row.Extended = null;

            // Rows are reused across lists: a process without extended values in this list has none.
            row.HasExtended = false;
        }

        // Appended: one command line (or null) per process.
        if (reader.Remaining > 0)
        {
            if (reader.ReadCount(sizeof(int)) != count)
            {
                throw new ProtocolException("Command lines do not match the process list.");
            }

            for (var i = 0; i < count; i++)
            {
                rows[i].CommandLine = reader.ReadNullableString(rows[i].Previous?.CommandLine);
            }
        }

        // Appended: the fields that could not be read for each process.
        if (reader.Remaining > 0)
        {
            if (reader.ReadCount(sizeof(int)) != count)
            {
                throw new ProtocolException("Unavailable fields do not match the process list.");
            }

            for (var i = 0; i < count; i++)
            {
                rows[i].Unavailable = (ProcessFields)reader.ReadInt32() & KnownFields;
            }
        }

        // Appended: the Task-Manager-level values (or none) per process. An unchanged process keeps its record.
        if (reader.Remaining > 0)
        {
            if (reader.ReadCount(1) != count)
            {
                throw new ProtocolException("Extended values do not match the process list.");
            }

            for (var i = 0; i < count; i++)
            {
                ref var row = ref rows[i];
                if (!reader.ReadBool())
                {
                    continue;
                }

                var values = new ProcessExtendedValues();
                MessageCodec.ReadExtended(ref reader, ref values, row.Previous?.Extended);
                row.ExtendedValues = values;
                row.HasExtended = true;
            }
        }

        // Appended: cumulative counters per process with extended values.
        if (reader.Remaining > 0)
        {
            if (reader.ReadCount(1) != count)
            {
                throw new ProtocolException("Cumulative counters do not match the process list.");
            }

            for (var i = 0; i < count; i++)
            {
                ref var row = ref rows[i];
                if (reader.ReadBool() != row.HasExtended)
                {
                    throw new ProtocolException("Cumulative counters do not match the extended values.");
                }

                if (!row.HasExtended)
                {
                    continue;
                }

                var values = row.ExtendedValues;
                values.IoReadBytesTotal = reader.ReadUInt64();
                values.IoWriteBytesTotal = reader.ReadUInt64();
                values.IoOtherBytesTotal = reader.ReadUInt64();
                values.IoReadOperationsTotal = reader.ReadUInt64();
                values.IoWriteOperationsTotal = reader.ReadUInt64();
                values.IoOtherOperationsTotal = reader.ReadUInt64();
                values.PageFaultsTotal = reader.ReadUInt64();
                row.ExtendedValues = values;
            }
        }

        // Appended: session user and services per process with extended values (older writers: they stay null).
        if (reader.Remaining > 0)
        {
            if (reader.ReadCount(1) != count)
            {
                throw new ProtocolException("Process origins do not match the process list.");
            }

            for (var i = 0; i < count; i++)
            {
                ref var row = ref rows[i];
                if (reader.ReadBool() != row.HasExtended)
                {
                    throw new ProtocolException("Process origins do not match the extended values.");
                }

                if (!row.HasExtended)
                {
                    continue;
                }

                var previous = row.Previous?.Extended;
                var values = row.ExtendedValues;
                values.SessionUserName = reader.ReadNullableString(previous?.SessionUserName);
                values.Services = reader.ReadNullableString(previous?.Services);
                row.ExtendedValues = values;
            }
        }

        for (var i = 0; i < count; i++)
        {
            ref var row = ref rows[i];
            if (row.HasExtended)
            {
                var previous = row.Previous?.Extended;
                row.Extended = row.ExtendedValues.Matches(previous) ? previous : row.ExtendedValues.ToInfo();
            }
        }

        var processes = new ProcessInfo[count];
        _current.Clear();
        for (var i = 0; i < count; i++)
        {
            ref var row = ref rows[i];
            var info = row.Previous is { } previous && row.Matches(previous) ? previous : row.Create();
            processes[i] = info;
            _current[(info.ProcessId, info.StartTimeTicks)] = info;
            row.Previous = null;
        }

        (_previous, _current) = (_current, _previous);
        _current.Clear();
        return new ProcessSnapshot(time, fields, processes);
    }

    /// <summary>One decoded process before its record is built (the appended lists come after all processes).</summary>
    private struct Row
    {
        public int ProcessId;
        public int ParentProcessId;
        public long StartTimeTicks;
        public string Name;
        public string? ExecutablePath;
        public string? UserName;
        public string GroupKey;
        public double CpuPercent;
        public ulong WorkingSetBytes;
        public ulong PrivateBytes;
        public int ThreadCount;
        public int HandleCount;
        public double IoReadRate;
        public double IoWriteRate;
        public string? CommandLine;
        public ProcessFields Unavailable;
        public ProcessExtendedInfo? Extended;
        public ProcessExtendedValues ExtendedValues;
        public bool HasExtended;
        public ProcessInfo? Previous;

        public readonly bool Matches(ProcessInfo p) =>
            p.ParentProcessId == ParentProcessId && ReferenceEquals(p.Name, Name) &&
            ReferenceEquals(p.ExecutablePath, ExecutablePath) && ReferenceEquals(p.UserName, UserName) &&
            ReferenceEquals(p.GroupKey, GroupKey) && ReferenceEquals(p.CommandLine, CommandLine) &&
            Same(p.CpuPercent, CpuPercent) && p.WorkingSetBytes == WorkingSetBytes && p.PrivateBytes == PrivateBytes &&
            p.ThreadCount == ThreadCount && p.HandleCount == HandleCount && Same(p.IoReadRate, IoReadRate) &&
            Same(p.IoWriteRate, IoWriteRate) && p.Unavailable == Unavailable && ReferenceEquals(p.Extended, Extended);

        public readonly ProcessInfo Create() => new(ProcessId, ParentProcessId, StartTimeTicks, Name, ExecutablePath,
            UserName, GroupKey, CpuPercent, WorkingSetBytes, PrivateBytes, ThreadCount, HandleCount, IoReadRate,
            IoWriteRate, CommandLine, Unavailable, Extended);

        // Bitwise, so NaN equals NaN and 0.0 differs from -0.0.
        private static bool Same(double a, double b) => BitConverter.DoubleToInt64Bits(a) == BitConverter.DoubleToInt64Bits(b);
    }
}
