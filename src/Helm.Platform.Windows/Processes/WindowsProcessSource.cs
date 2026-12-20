using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Helm.Core.Processes;
using static Helm.Platform.Windows.Interop.NativeMethods;

namespace Helm.Platform.Windows.Processes;

/// <summary>
/// All processes from one <c>NtQuerySystemInformation(SystemProcessInformation)</c> call: the same snapshot Task
/// Manager uses, readable without elevation for every process including protected ones.
/// </summary>
/// <remarks>
/// <para>
/// Steady state allocates nothing: the native buffer is reused (and only grows), and names are cached by (pid,
/// create time), so a string is created once per new process. Cache entries of exited processes are dropped after
/// each read.
/// </para>
/// <para>
/// Field mapping: CPU time = UserTime + KernelTime; working set = WorkingSetSize; private bytes =
/// WorkingSetPrivateSize, the private working set (resident pages no other process shares: Task Manager's "Memory"
/// and "Memory (active private working set)", and the same meaning as Linux RSS minus shared pages; it is in the same
/// snapshot, so it costs nothing extra); I/O = ReadTransferCount / WriteTransferCount / OtherTransferCount, which
/// count every call on any handle (files, devices, pipes, sockets), not only storage, and the matching
/// *OperationCount (so the per-process "disk" figure on Windows is all I/O: no disk-only per-process counter exists
/// without elevation, see the remarks on I/O below); start time = CreateTime (FILETIME, UTC); peak working set = PeakWorkingSetSize; page
/// faults = PageFaultCount (all faults, soft and hard, as Task Manager's "Page faults"); commit = PagefileUsage, the
/// private commit charge (Task Manager's "Commit size"; PrivatePageCount is the same number, measured equal for every
/// process); pools = QuotaPagedPoolUsage / QuotaNonPagedPoolUsage; base priority and session
/// as listed. The Idle "process" (pid 0) is left out: its CPU time is idle time, not work. A process without a create
/// time would get start time 0 (unknown); on Windows 11 26200 every listed process, System included (boot time), has
/// one.
/// </para>
/// <para>
/// I/O: the transfer counts are all I/O through the process's handles (files, but also network sockets, named pipes
/// and device I/O such as a webcam or a USB device), measured at the I/O manager, not at the disk: a download or a
/// pipe shows up here, and cache hits count as reads. They must be labelled "I/O", not "Disk". A disk-only
/// per-process figure (what Task Manager's Disk column shows) needs the kernel's DiskIo/FileIo trace events, which only
/// an administrator can enable, so it is not offered here (it would belong in an elevated-only
/// <see cref="IProcessMetricSource"/> like per-app network traffic).
/// </para>
/// <para>
/// Status: suspended when every thread record that follows the process entry is Waiting with wait reason
/// Suspended (the rule System Informer uses; Task Manager shows the same processes as "Suspended", UWP apps in the
/// background included). A process without threads counts as running.
/// </para>
/// <para>
/// GDI and USER objects (<see cref="ProcessFields.GuiObjects"/>) are an expensive field: <c>GetGuiResources</c>
/// needs a process handle. While enabled, one PROCESS_QUERY_LIMITED_INFORMATION handle per process is opened on the
/// first read and kept until the process is gone or the field is switched off, so a read costs two
/// <c>GetGuiResources</c> calls per process instead of an <c>OpenProcess</c> each time. Processes that refuse even
/// that right (protected ones) report the field as missing. While switched off no handle is held.
/// </para>
/// <para>
/// Details: path via <c>QueryFullProcessImageNameW</c>, command line via
/// <c>NtQueryInformationProcess(ProcessCommandLineInformation)</c>, user and elevation via the process token,
/// architecture via <c>GetProcessInformation(ProcessMachineTypeInfo)</c> (x64 emulated on Arm64 included; falls back
/// to <c>IsWow64Process2</c> before Windows 11) and the description from the executable's version resource
/// (<see cref="FileVersionInfo"/>, cached per path). All need only PROCESS_QUERY_LIMITED_INFORMATION; processes that
/// refuse even that (protected and some system processes) keep the name only. The token of another user's process is
/// usually not readable without elevation, so its user and elevation are null. The session user and the hosted
/// services (<see cref="WindowsProcessOrigins"/>) need no process handle and are known for those too.
/// </para>
/// <para>
/// Cost is in the kernel, not here: on Windows 11 26200 (Ryzen 9 9950X3D, ~740 processes, ~19 000 threads) one
/// <c>NtQuerySystemInformation</c> call takes about 25 ms of CPU, the same as <c>Process.GetProcesses()</c> and
/// <c>SystemExtendedProcessInformation</c>; querying each process separately was not cheaper (15 ms for the 572 it could
/// open). So the read interval, not this code, decides the background cost. Walking the thread records for the status
/// is a few microseconds on top.
/// </para>
/// <para>
/// Thread-safety: callers use it from the sampling thread; a lock guards against <see cref="Dispose"/> racing a read.
/// <see cref="EnabledExpensiveFields"/> may be set from any thread and takes effect at the next read.
/// </para>
/// </remarks>
[SupportedOSPlatform("windows")]
internal sealed unsafe class WindowsProcessSource : IProcessSource, IProcessSourceOptions, IDisposable
{
    private const int InitialBufferBytes = 1 << 20;
    private const int BufferGranularity = 64 * 1024;
    private const int MaxQueryAttempts = 6;

    /// <summary>Distinct executables whose description is cached; the cache starts over beyond this.</summary>
    private const int MaxCachedDescriptions = 4096;

    private const ProcessFields Expensive = ProcessFields.GuiObjects;

    private readonly Lock _lock = new();
    private readonly Dictionary<ProcessKey, CachedProcess> _processes = [];
    private readonly Dictionary<string, string?> _descriptions = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<Account> _accounts = [];
    private readonly WindowsProcessOrigins _origins = new(TimeProvider.System);
    private byte* _buffer;
    private int _bufferBytes;
    private byte[] _commandLineBuffer = new byte[4096];
    private uint _generation;
    private int _enabledExpensive;
    private int _guiHandles;
    private bool _disposed;

    private WindowsProcessSource()
    {
        Grow(InitialBufferBytes);
    }

    ~WindowsProcessSource()
    {
        Free();
    }

    public ProcessFields SupportedFields => ProcessFields.ParentProcessId | ProcessFields.StartTime |
        ProcessFields.CpuTime | ProcessFields.WorkingSet | ProcessFields.PrivateBytes | ProcessFields.ThreadCount |
        ProcessFields.HandleCount | ProcessFields.IoBytes | ProcessFields.PeakWorkingSet | ProcessFields.PageFaults |
        ProcessFields.CommitBytes | ProcessFields.PoolBytes | ProcessFields.BasePriority | ProcessFields.SessionId |
        ProcessFields.IoOther | ProcessFields.IoOperations | ProcessFields.Status | ProcessFields.GuiObjects;

    public ProcessFields ExpensiveFields => Expensive;

    public ProcessFields EnabledExpensiveFields
    {
        get => (ProcessFields)Volatile.Read(ref _enabledExpensive);
        set => Volatile.Write(ref _enabledExpensive, (int)(value & Expensive));
    }

    /// <summary>Bytes of the native process buffer (grows to the largest snapshot seen).</summary>
    internal int BufferBytes => _bufferBytes;

    /// <summary>Process handles currently held for the GDI/USER object counts.</summary>
    internal int GuiHandles => _guiHandles;

    /// <exception cref="InvalidOperationException">The process list cannot be read.</exception>
    public static WindowsProcessSource Create()
    {
        var source = new WindowsProcessSource();
        if (!source.Read([]))
        {
            source.Dispose();
            throw new InvalidOperationException("NtQuerySystemInformation(SystemProcessInformation) failed.");
        }

        return source;
    }

    public bool Read(List<ProcessCounters> processes)
    {
        ArgumentNullException.ThrowIfNull(processes);
        processes.Clear();
        lock (_lock)
        {
            if (_disposed || !Query(out var length))
            {
                return false;
            }

            var readGui = (EnabledExpensiveFields & ProcessFields.GuiObjects) != 0;
            if (!readGui && _guiHandles > 0)
            {
                CloseGuiHandles();
            }

            var generation = ++_generation;
            var end = _buffer + length;
            var entry = _buffer;
            while (entry + sizeof(SystemProcessInfo) <= end)
            {
                var info = (SystemProcessInfo*)entry;
                var next = entry + info->NextEntryOffset;
                var entryEnd = info->NextEntryOffset == 0 || next > end ? end : next;
                var processId = (int)info->UniqueProcessId;
                if (processId != 0)
                {
                    var start = ProcessHandles.ToStartTicks(info->CreateTime);
                    ref var cached = ref Remember(new ProcessKey(processId, start), info->ImageName, generation, end);
                    cached.SessionId = info->SessionId;
                    var counters = new ProcessCounters
                    {
                        ProcessId = processId,
                        ParentProcessId = (int)info->InheritedFromUniqueProcessId,
                        StartTimeTicks = start,
                        CpuTimeTicks = NonNegative(info->UserTime) + NonNegative(info->KernelTime),
                        WorkingSetBytes = info->WorkingSetSize,
                        PrivateBytes = NonNegative(info->WorkingSetPrivateSize),
                        ThreadCount = (int)info->NumberOfThreads,
                        HandleCount = (int)info->HandleCount,
                        IoReadBytes = NonNegative(info->ReadTransferCount),
                        IoWriteBytes = NonNegative(info->WriteTransferCount),
                        PeakWorkingSetBytes = info->PeakWorkingSetSize,
                        PageFaults = info->PageFaultCount,
                        CommitBytes = info->PagefileUsage,
                        PagedPoolBytes = info->QuotaPagedPoolUsage,
                        NonPagedPoolBytes = info->QuotaNonPagedPoolUsage,
                        BasePriority = info->BasePriority,
                        SessionId = (int)info->SessionId,
                        IoOtherBytes = NonNegative(info->OtherTransferCount),
                        IoReadOperations = NonNegative(info->ReadOperationCount),
                        IoWriteOperations = NonNegative(info->WriteOperationCount),
                        IoOtherOperations = NonNegative(info->OtherOperationCount),
                    };

                    if (TryGetStatus(info, entryEnd, out var status))
                    {
                        counters.Status = status;
                    }
                    else
                    {
                        counters.Missing |= ProcessFields.Status;
                    }

                    if (readGui)
                    {
                        ReadGuiObjects(ref cached, processId, start, info->NumberOfThreads, ref counters);
                    }
                    else
                    {
                        counters.Missing |= ProcessFields.GuiObjects;
                    }

                    processes.Add(counters);
                }

                if (info->NextEntryOffset == 0)
                {
                    break;
                }

                entry += info->NextEntryOffset;
            }

            // Removing during enumeration is allowed for Dictionary since .NET Core 3.0 and allocates nothing.
            foreach (var pair in _processes)
            {
                if (pair.Value.Generation != generation)
                {
                    CloseGuiHandle(pair.Value.GuiHandle);
                    _processes.Remove(pair.Key);
                }
            }

            return true;
        }
    }

    public bool TryGetDetails(int processId, long startTimeTicks, [MaybeNullWhen(false)] out ProcessDetails details)
    {
        lock (_lock)
        {
            if (_disposed || !_processes.TryGetValue(new ProcessKey(processId, startTimeTicks), out var cached))
            {
                // Not in the last list: nothing is known, not even a name. The contract's out parameter has no
                // "maybe null" annotation, so callers must check for null after false (the tracker does).
                details = null;
                return false;
            }

            // Neither needs a process handle, so protected service hosts still tell whose session and which services.
            var sessionUser = _origins.SessionUserOf(cached.SessionId);
            var services = _origins.ServicesOf(processId, startTimeTicks);
            var handle = ProcessHandles.Open(processId, startTimeTicks, 0, out _, out _);
            if (handle == 0)
            {
                // Protected, another session's system process, or exited since the read: little more than the name.
                details = new ProcessDetails(cached.Name, null, null, null, SessionUserName: sessionUser,
                    Services: services);
                return false;
            }

            try
            {
                var path = QueryPath(handle);
                var (user, elevated) = QueryToken(handle);
                details = new ProcessDetails(cached.Name, path, QueryCommandLine(handle), user, elevated,
                    QueryArchitecture(handle), path is null ? null : Describe(path), sessionUser, services);
                return true;
            }
            finally
            {
                CloseProcessHandle(handle);
            }
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _disposed = true;
            CloseGuiHandles();
            Free();
        }

        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// Running or suspended from the thread records that follow a process entry; false when they do not fit inside
    /// the entry (a layout error, not a status).
    /// </summary>
    internal static bool TryGetStatus(SystemProcessInfo* info, byte* entryEnd, out ProcessStatus status)
    {
        status = ProcessStatus.Running;
        var count = info->NumberOfThreads;
        var threads = (SystemThreadInfo*)(info + 1);
        if ((byte*)threads + ((long)count * sizeof(SystemThreadInfo)) > entryEnd)
        {
            return false;
        }

        if (count == 0)
        {
            return true;
        }

        for (var i = 0; i < count; i++)
        {
            if (threads[i].ThreadState != ThreadStateWaiting || threads[i].WaitReason != WaitReasonSuspended)
            {
                return true;
            }
        }

        status = ProcessStatus.Suspended;
        return true;
    }

    /// <summary>Maps an IMAGE_FILE_MACHINE_* value to the architecture HELM shows.</summary>
    internal static ProcessArchitecture ToArchitecture(ushort machine) => machine switch
    {
        ImageFileMachineI386 => ProcessArchitecture.X86,
        ImageFileMachineAmd64 => ProcessArchitecture.X64,
        ImageFileMachineArm or ImageFileMachineThumb or ImageFileMachineArmNt => ProcessArchitecture.Arm,
        ImageFileMachineArm64 => ProcessArchitecture.Arm64,
        _ => ProcessArchitecture.Unknown,
    };

    private ref CachedProcess Remember(ProcessKey key, in UnicodeString imageName, uint generation, byte* end)
    {
        ref var cached = ref CollectionsMarshal.GetValueRefOrAddDefault(_processes, key, out var exists);
        if (!exists)
        {
            var text = (char*)imageName.Buffer;
            var chars = imageName.Length / 2;
            // The name lives inside the same buffer; anything else would be a layout error, not a name.
            var valid = text != null && (byte*)text >= _buffer && (byte*)(text + chars) <= end;
            cached.Name = valid ? new string(text, 0, chars) : string.Empty;
        }

        cached.Generation = generation;
        return ref cached;
    }

    private void ReadGuiObjects(ref CachedProcess cached, int processId, long start, uint threads,
        ref ProcessCounters counters)
    {
        if (threads == 0 && cached.Gui == GuiAccess.Open)
        {
            // Exited, kept alive only by a handle (ours or someone else's): nothing to count any more.
            CloseGuiHandle(cached.GuiHandle);
            cached.GuiHandle = 0;
            cached.Gui = GuiAccess.Unavailable;
        }

        if (cached.Gui == GuiAccess.Unknown)
        {
            var handle = threads == 0 ? 0 : ProcessHandles.Open(processId, start, 0, out _, out _);
            cached.Gui = handle == 0 ? GuiAccess.Unavailable : GuiAccess.Open;
            cached.GuiHandle = handle;
            _guiHandles += handle == 0 ? 0 : 1;
        }

        if (cached.Gui != GuiAccess.Open)
        {
            counters.Missing |= ProcessFields.GuiObjects;
            return;
        }

        // 0 is a real count for processes without a desktop (services); a failure also returns 0 but sets an error.
        var gdi = GetGuiResources(cached.GuiHandle, GuiResourcesGdiObjects);
        var gdiError = gdi == 0 ? Marshal.GetLastPInvokeError() : 0;
        var user = GetGuiResources(cached.GuiHandle, GuiResourcesUserObjects);
        var userError = user == 0 ? Marshal.GetLastPInvokeError() : 0;
        if (gdiError != 0 || userError != 0)
        {
            // Not countable for this process (it has no access to its window station, or is exiting): stop asking.
            CloseGuiHandle(cached.GuiHandle);
            cached.GuiHandle = 0;
            cached.Gui = GuiAccess.Unavailable;
            counters.Missing |= ProcessFields.GuiObjects;
            return;
        }

        counters.GdiObjects = (int)gdi;
        counters.UserObjects = (int)user;
    }

    private void CloseGuiHandle(nint handle)
    {
        if (handle != 0)
        {
            CloseProcessHandle(handle);
            _guiHandles--;
        }
    }

    private void CloseGuiHandles()
    {
        foreach (var key in _processes.Keys)
        {
            // Changing a value through its reference does not invalidate the enumeration.
            ref var cached = ref CollectionsMarshal.GetValueRefOrNullRef(_processes, key);
            CloseGuiHandle(cached.GuiHandle);
            cached.GuiHandle = 0;
            cached.Gui = GuiAccess.Unknown;
        }

        _guiHandles = 0;
    }

    private bool Query(out int length)
    {
        for (var attempt = 0; attempt < MaxQueryAttempts; attempt++)
        {
            uint returned = 0;
            var status = NtQuerySystemInformation(SysInfoClassProcess, _buffer, (uint)_bufferBytes, &returned);
            if (status >= 0)
            {
                length = (int)Math.Min(returned, (uint)_bufferBytes);
                return true;
            }

            if (status is not (StatusInfoLengthMismatch or StatusBufferTooSmall))
            {
                break;
            }

            // Processes and threads come and go between calls: leave headroom so the retry fits.
            var needed = Math.Max((long)returned, _bufferBytes) * 5 / 4;
            if (needed > int.MaxValue / 2)
            {
                break;
            }

            Grow((int)needed);
        }

        length = 0;
        return false;
    }

    private void Grow(int bytes)
    {
        bytes = (bytes + BufferGranularity - 1) / BufferGranularity * BufferGranularity;
        Free();
        _buffer = (byte*)NativeMemory.AlignedAlloc((nuint)bytes, 16);
        _bufferBytes = bytes;
    }

    private void Free()
    {
        if (_buffer != null)
        {
            NativeMemory.AlignedFree(_buffer);
            _buffer = null;
            _bufferBytes = 0;
        }
    }

    private static string? QueryPath(nint process)
    {
        const int MaxPath = 32768;
        Span<char> small = stackalloc char[512];
        fixed (char* name = small)
        {
            var size = (uint)small.Length;
            if (QueryFullProcessImageName(process, 0, name, &size))
            {
                return new string(name, 0, (int)size);
            }

            if (Marshal.GetLastPInvokeError() != ErrorInsufficientBuffer)
            {
                return null;
            }
        }

        var large = new char[MaxPath];
        fixed (char* name = large)
        {
            var size = (uint)large.Length;
            return QueryFullProcessImageName(process, 0, name, &size) ? new string(name, 0, (int)size) : null;
        }
    }

    private string? QueryCommandLine(nint process)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            uint returned = 0;
            fixed (byte* buffer = _commandLineBuffer)
            {
                var status = NtQueryInformationProcess(process, ProcessInfoClassCommandLine, buffer,
                    (uint)_commandLineBuffer.Length, &returned);
                if (status >= 0)
                {
                    var text = (UnicodeString*)buffer;
                    var chars = text->Length / 2;
                    var start = (byte*)text->Buffer;
                    if (text->Buffer == 0 || chars == 0)
                    {
                        return string.Empty;
                    }

                    return start >= buffer && start + text->Length <= buffer + _commandLineBuffer.Length
                        ? new string((char*)start, 0, chars)
                        : null;
                }

                if (status is not (StatusInfoLengthMismatch or StatusBufferTooSmall or StatusBufferOverflow) ||
                    returned <= _commandLineBuffer.Length)
                {
                    return null;
                }
            }

            _commandLineBuffer = new byte[returned];
        }

        return null;
    }

    /// <summary>Owner and elevation from the process token; each null when the token or that fact is not readable.</summary>
    private (string? User, bool? Elevated) QueryToken(nint process)
    {
        nint token;
        if (!OpenProcessToken(process, TokenQuery, &token))
        {
            return (null, null);
        }

        try
        {
            uint returned;
            uint elevation;
            bool? elevated = GetTokenInformation(token, TokenInformationClassElevation, &elevation, sizeof(uint),
                &returned)
                ? elevation != 0
                : null;

            // TOKEN_USER is a SID_AND_ATTRIBUTES (16 bytes) followed by the SID (at most 68 bytes).
            var buffer = stackalloc byte[256];
            if (!GetTokenInformation(token, TokenInformationClassUser, buffer, 256, &returned))
            {
                return (null, elevated);
            }

            var sid = *(void**)buffer;
            var sidLength = (int)GetLengthSid(sid);
            return (LookupAccount(new ReadOnlySpan<byte>(sid, sidLength), sid), elevated);
        }
        finally
        {
            CloseProcessHandle(token);
        }
    }

    private static ProcessArchitecture QueryArchitecture(nint process)
    {
        // PROCESS_MACHINE_INFORMATION: USHORT ProcessMachine, USHORT reserved, DWORD attributes.
        ulong machineInfo = 0;
        if (GetProcessInformation(process, ProcessMachineTypeInfo, &machineInfo, sizeof(ulong)))
        {
            return ToArchitecture((ushort)machineInfo);
        }

        ushort processMachine;
        ushort nativeMachine;
        if (!IsWow64Process2(process, &processMachine, &nativeMachine))
        {
            return ProcessArchitecture.Unknown;
        }

        // Unknown means "not running under WOW64": the process has the machine's native architecture.
        return ToArchitecture(processMachine == ImageFileMachineUnknown ? nativeMachine : processMachine);
    }

    /// <summary>The file description of the executable's version resource, cached per path; null when there is none.</summary>
    private string? Describe(string path)
    {
        if (_descriptions.TryGetValue(path, out var cached))
        {
            return cached;
        }

        string? description;
        try
        {
            description = FileVersionInfo.GetVersionInfo(path).FileDescription;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            description = null;
        }

        description = string.IsNullOrWhiteSpace(description) ? null : description.Trim();
        if (_descriptions.Count >= MaxCachedDescriptions)
        {
            _descriptions.Clear();
        }

        _descriptions[path] = description;
        return description;
    }

    /// <summary>
    /// Account name for a SID, cached: <c>LookupAccountSidW</c> is a call into LSA (and for domain accounts possibly
    /// to a domain controller), while a machine has only a handful of distinct process owners.
    /// </summary>
    private string? LookupAccount(ReadOnlySpan<byte> sidBytes, void* sid)
    {
        foreach (var account in _accounts)
        {
            if (sidBytes.SequenceEqual(account.Sid))
            {
                return account.Name;
            }
        }

        const int Capacity = 256;
        var name = stackalloc char[Capacity];
        var domain = stackalloc char[Capacity];
        uint nameLength = Capacity;
        uint domainLength = Capacity;
        int use;
        // Task Manager shows the account name without the domain ("SYSTEM", "LOCAL SERVICE", the user's name).
        string? result = LookupAccountSid(null, sid, name, &nameLength, domain, &domainLength, &use)
            ? new string(name, 0, (int)nameLength)
            : null;
        _accounts.Add(new Account(sidBytes.ToArray(), result));
        return result;
    }

    private static ulong NonNegative(long value) => value > 0 ? (ulong)value : 0;

    private readonly record struct ProcessKey(int ProcessId, long StartTimeTicks);

    private enum GuiAccess : byte
    {
        Unknown,
        Open,
        Unavailable,
    }

    private struct CachedProcess
    {
        public string Name;
        public uint Generation;

        /// <summary>Handle kept for <c>GetGuiResources</c> while GUI objects are read; 0 otherwise.</summary>
        public nint GuiHandle;

        public GuiAccess Gui;

        /// <summary>Terminal session (0 for services), for the session user in the details.</summary>
        public uint SessionId;
    }

    private sealed record Account(byte[] Sid, string? Name);
}
