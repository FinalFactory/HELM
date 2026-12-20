namespace Helm.Core.Processes;

/// <summary>
/// The values of a <see cref="ProcessExtendedInfo"/> as a value type. Producers (the tracker, the IPC decoder) fill
/// one without allocating and compare it with the previous record (<see cref="Matches"/>), so an unchanged process
/// keeps its record instead of getting a new one per read. Equality is by value: NaN equals NaN, strings by content.
/// </summary>
public record struct ProcessExtendedValues
{
    public ProcessExtendedValues()
    {
    }

    public TimeSpan CpuTime { get; set; }
    public ulong PeakWorkingSetBytes { get; set; }
    public long PrivateBytesDelta { get; set; }
    public long WorkingSetDelta { get; set; }
    public double PageFaultRate { get; set; } = double.NaN;
    public ulong CommitBytes { get; set; }
    public ulong PagedPoolBytes { get; set; }
    public ulong NonPagedPoolBytes { get; set; }
    public int BasePriority { get; set; }
    public int SessionId { get; set; }
    public double IoOtherRate { get; set; } = double.NaN;
    public double IoReadOperationRate { get; set; } = double.NaN;
    public double IoWriteOperationRate { get; set; } = double.NaN;
    public double IoOtherOperationRate { get; set; } = double.NaN;
    public ProcessStatus Status { get; set; }
    public int GdiObjects { get; set; }
    public int UserObjects { get; set; }
    public double GpuPercent { get; set; } = double.NaN;
    public string? GpuEngine { get; set; }
    public ulong GpuDedicatedBytes { get; set; }
    public ulong GpuSharedBytes { get; set; }
    public double NetworkReceiveRate { get; set; } = double.NaN;
    public double NetworkSendRate { get; set; } = double.NaN;
    public bool? IsElevated { get; set; }
    public ProcessArchitecture Architecture { get; set; }
    public string? Description { get; set; }
    public ulong IoReadBytesTotal { get; set; }
    public ulong IoWriteBytesTotal { get; set; }
    public ulong IoOtherBytesTotal { get; set; }
    public ulong IoReadOperationsTotal { get; set; }
    public ulong IoWriteOperationsTotal { get; set; }
    public ulong IoOtherOperationsTotal { get; set; }
    public ulong PageFaultsTotal { get; set; }
    public string? SessionUserName { get; set; }
    public string? Services { get; set; }

    /// <summary>The values of an existing record.</summary>
    public static ProcessExtendedValues From(ProcessExtendedInfo info)
    {
        ArgumentNullException.ThrowIfNull(info);
        return new ProcessExtendedValues
        {
            CpuTime = info.CpuTime,
            PeakWorkingSetBytes = info.PeakWorkingSetBytes,
            PrivateBytesDelta = info.PrivateBytesDelta,
            WorkingSetDelta = info.WorkingSetDelta,
            PageFaultRate = info.PageFaultRate,
            CommitBytes = info.CommitBytes,
            PagedPoolBytes = info.PagedPoolBytes,
            NonPagedPoolBytes = info.NonPagedPoolBytes,
            BasePriority = info.BasePriority,
            SessionId = info.SessionId,
            IoOtherRate = info.IoOtherRate,
            IoReadOperationRate = info.IoReadOperationRate,
            IoWriteOperationRate = info.IoWriteOperationRate,
            IoOtherOperationRate = info.IoOtherOperationRate,
            Status = info.Status,
            GdiObjects = info.GdiObjects,
            UserObjects = info.UserObjects,
            GpuPercent = info.GpuPercent,
            GpuEngine = info.GpuEngine,
            GpuDedicatedBytes = info.GpuDedicatedBytes,
            GpuSharedBytes = info.GpuSharedBytes,
            NetworkReceiveRate = info.NetworkReceiveRate,
            NetworkSendRate = info.NetworkSendRate,
            IsElevated = info.IsElevated,
            Architecture = info.Architecture,
            Description = info.Description,
            IoReadBytesTotal = info.IoReadBytesTotal,
            IoWriteBytesTotal = info.IoWriteBytesTotal,
            IoOtherBytesTotal = info.IoOtherBytesTotal,
            IoReadOperationsTotal = info.IoReadOperationsTotal,
            IoWriteOperationsTotal = info.IoWriteOperationsTotal,
            IoOtherOperationsTotal = info.IoOtherOperationsTotal,
            PageFaultsTotal = info.PageFaultsTotal,
            SessionUserName = info.SessionUserName,
            Services = info.Services,
        };
    }

    /// <summary>Whether <paramref name="info"/> holds exactly these values (no allocation).</summary>
    public readonly bool Matches(ProcessExtendedInfo? info) => info is not null && Equals(From(info));

    /// <summary>A new immutable record with these values.</summary>
    public readonly ProcessExtendedInfo ToInfo() => new()
    {
        CpuTime = CpuTime,
        PeakWorkingSetBytes = PeakWorkingSetBytes,
        PrivateBytesDelta = PrivateBytesDelta,
        WorkingSetDelta = WorkingSetDelta,
        PageFaultRate = PageFaultRate,
        CommitBytes = CommitBytes,
        PagedPoolBytes = PagedPoolBytes,
        NonPagedPoolBytes = NonPagedPoolBytes,
        BasePriority = BasePriority,
        SessionId = SessionId,
        IoOtherRate = IoOtherRate,
        IoReadOperationRate = IoReadOperationRate,
        IoWriteOperationRate = IoWriteOperationRate,
        IoOtherOperationRate = IoOtherOperationRate,
        Status = Status,
        GdiObjects = GdiObjects,
        UserObjects = UserObjects,
        GpuPercent = GpuPercent,
        GpuEngine = GpuEngine,
        GpuDedicatedBytes = GpuDedicatedBytes,
        GpuSharedBytes = GpuSharedBytes,
        NetworkReceiveRate = NetworkReceiveRate,
        NetworkSendRate = NetworkSendRate,
        IsElevated = IsElevated,
        Architecture = Architecture,
        Description = Description,
        IoReadBytesTotal = IoReadBytesTotal,
        IoWriteBytesTotal = IoWriteBytesTotal,
        IoOtherBytesTotal = IoOtherBytesTotal,
        IoReadOperationsTotal = IoReadOperationsTotal,
        IoWriteOperationsTotal = IoWriteOperationsTotal,
        IoOtherOperationsTotal = IoOtherOperationsTotal,
        PageFaultsTotal = PageFaultsTotal,
        SessionUserName = SessionUserName,
        Services = Services,
    };
}
