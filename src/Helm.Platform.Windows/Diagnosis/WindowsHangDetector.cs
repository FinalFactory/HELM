using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Helm.Core.Diagnosis;
using Helm.Platform.Windows.Processes;
using static Helm.Platform.Windows.Interop.NativeMethods;

namespace Helm.Platform.Windows.Diagnosis;

/// <summary>
/// Finds application windows that do not answer: visible, unowned top-level windows that are not tool windows,
/// which the window manager reports as hung (IsHungAppWindow: the thread has not read its messages for 5 s while not
/// waiting for input). Nothing is sent to the windows, so a hung window cannot block the caller. Cloaked windows
/// (suspended Store apps, other virtual desktops) are skipped.
/// </summary>
/// <remarks>
/// One call at a time (the <see cref="IHangDetector"/> contract). Allocates nothing in steady state: the window
/// handles go into a reusable array, names and titles are only read for hung windows, and a window that is still
/// hung with the same title is reported with the record of the previous call. Process names are cached per
/// (pid, start time).
/// </remarks>
[SupportedOSPlatform("windows")]
internal sealed unsafe class WindowsHangDetector : IHangDetector
{
    private const int TitleCapacity = 256;
    private const int MaxCachedProcesses = 64;

    private readonly Dictionary<int, (long StartTicks, string Name)> _names = [];
    private List<(nint Window, HungWindow Record)> _reported = new(8);
    private List<(nint Window, HungWindow Record)> _reporting = new(8);
    private readonly uint _onlyProcessId;
    private nint[] _windows;

    public WindowsHangDetector()
        : this(initialCapacity: 512)
    {
    }

    /// <summary>
    /// For tests: a small capacity exercises growing the window buffer; <paramref name="onlyProcessId"/> (0: all)
    /// limits the report to one process's windows, so other applications on a shared desktop that hang or recover
    /// meanwhile cannot change what a test sees.
    /// </summary>
    internal WindowsHangDetector(int initialCapacity, int onlyProcessId = 0)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(initialCapacity, 1);
        ArgumentOutOfRangeException.ThrowIfNegative(onlyProcessId);
        _windows = new nint[initialCapacity];
        _onlyProcessId = (uint)onlyProcessId;
    }

    /// <summary>Top-level windows seen by the last call (for measurements).</summary>
    internal int LastWindowCount { get; private set; }

    /// <summary>
    /// <c>IsHungAppWindow</c> reports a window only after it has not pumped messages for about 5 s, so every hang
    /// was already that old when first seen.
    /// </summary>
    public TimeSpan DetectionDelay => TimeSpan.FromSeconds(5);

    public void FindHungWindows(List<HungWindow> hung)
    {
        ArgumentNullException.ThrowIfNull(hung);
        hung.Clear();

        var count = CollectTopLevelWindows();
        LastWindowCount = count;
        _reporting.Clear();
        for (var i = 0; i < count; i++)
        {
            var window = _windows[i];
            if (IsCandidate(window) && IsWanted(window) && IsHungAppWindow(window) && !IsCloaked(window))
            {
                Add(hung, window);
            }
        }

        (_reported, _reporting) = (_reporting, _reported);
    }

    /// <summary>Visible, unowned and not a tool window: what the taskbar shows as an application window.</summary>
    internal static bool IsCandidate(nint window) =>
        IsWindowVisible(window)
        && GetWindow(window, GwOwner) == 0
        && (GetWindowLongPtr(window, GwlExStyle) & WsExToolWindow) == 0;

    private bool IsWanted(nint window)
    {
        if (_onlyProcessId == 0)
        {
            return true;
        }

        uint processId = 0;
        return GetWindowThreadProcessId(window, &processId) != 0 && processId == _onlyProcessId;
    }

    /// <summary>Fills <see cref="_windows"/> with all top-level windows; returns how many.</summary>
    private int CollectTopLevelWindows()
    {
        while (true)
        {
            var context = default(Collector);
            fixed (nint* buffer = _windows)
            {
                context.Buffer = buffer;
                context.Capacity = _windows.Length;

                // A failure leaves the windows collected so far; nothing else can be done about it.
                EnumWindows(&Collect, (nint)(&context));
            }

            if (context.Count <= _windows.Length)
            {
                return context.Count;
            }

            _windows = new nint[context.Count * 2];
        }
    }

    [UnmanagedCallersOnly]
    private static int Collect(nint window, nint parameter)
    {
        var context = (Collector*)parameter;
        if (context->Count < context->Capacity)
        {
            context->Buffer[context->Count] = window;
        }

        // Counted past the capacity, so the caller knows how large the next buffer must be.
        context->Count++;
        return 1;
    }

    private static bool IsCloaked(nint window)
    {
        int cloaked = 0;
        return DwmGetWindowAttribute(window, DwmwaCloaked, &cloaked, sizeof(int)) == 0 && cloaked != 0;
    }

    private void Add(List<HungWindow> hung, nint window)
    {
        uint processId = 0;
        if (GetWindowThreadProcessId(window, &processId) == 0 || processId == 0)
        {
            // The window was destroyed in the meantime.
            return;
        }

        var buffer = stackalloc char[TitleCapacity];
        var length = InternalGetWindowText(window, buffer, TitleCapacity);
        var title = new ReadOnlySpan<char>(buffer, Math.Clamp(length, 0, TitleCapacity - 1));

        // A window that stays hung is reported with the same record, so a long hang costs no allocation per poll.
        var record = FindReported(window, (int)processId, title)
            ?? new HungWindow((int)processId, ProcessName((int)processId), title.IsEmpty ? null : title.ToString());
        _reporting.Add((window, record));
        hung.Add(record);
    }

    private HungWindow? FindReported(nint window, int processId, ReadOnlySpan<char> title)
    {
        foreach (var (reportedWindow, record) in _reported)
        {
            if (reportedWindow == window && record.ProcessId == processId
                && title.SequenceEqual(record.WindowTitle.AsSpan()))
            {
                return record;
            }
        }

        return null;
    }

    /// <summary>
    /// The image file name ("explorer.exe"), cached per (pid, start time) so a reused pid is named afresh. When the
    /// process cannot be opened (protected processes), the name says so with its pid instead of guessing.
    /// </summary>
    private string ProcessName(int processId)
    {
        var process = OpenProcess(ProcessQueryLimitedInformation, 0, (uint)processId);
        if (process == 0)
        {
            return Unnamed(processId);
        }

        try
        {
            var startTicks = GetProcessTimes(process, out var creation, out _, out _, out _)
                ? ProcessHandles.ToStartTicks(creation)
                : 0;
            if (startTicks != 0 && _names.TryGetValue(processId, out var cached) && cached.StartTicks == startTicks)
            {
                return cached.Name;
            }

            const int capacity = 1024;
            var path = stackalloc char[capacity];
            var size = (uint)capacity;
            if (!QueryFullProcessImageName(process, 0, path, &size) || size == 0)
            {
                return Unnamed(processId);
            }

            var name = Path.GetFileName(new string(path, 0, (int)size));
            if (startTicks != 0)
            {
                if (_names.Count >= MaxCachedProcesses)
                {
                    _names.Clear();
                }

                _names[processId] = (startTicks, name);
            }

            return name;
        }
        finally
        {
            CloseProcessHandle(process);
        }
    }

    private static string Unnamed(int processId) =>
        string.Create(CultureInfo.InvariantCulture, $"Process {processId}");

    [StructLayout(LayoutKind.Sequential)]
    private struct Collector
    {
        public nint* Buffer;
        public int Capacity;
        public int Count;
    }
}
