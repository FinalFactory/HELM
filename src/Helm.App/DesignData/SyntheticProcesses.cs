using System.Globalization;
using Helm.Core.Processes;

namespace Helm.App.DesignData;

/// <summary>
/// The mockup's process list, grouped like a real one (several processes per application), plus filler, with
/// plausible values for every Task-Manager-level field (<see cref="ProcessExtendedInfo"/>) so the demo shows every
/// column. Per-process network traffic is added by <see cref="DemoNetwork"/>, which knows the demo's connections.
/// </summary>
public static class SyntheticProcesses
{
    private const double GiB = 1024.0 * 1024 * 1024;
    private const double MiB = 1024.0 * 1024;

    /// <summary>Logical processors of the demo machine (CPU time follows CPU share × processors × age).</summary>
    private const int LogicalProcessors = 32;

    /// <summary>How long the demo's applications have been running.</summary>
    private static readonly TimeSpan Uptime = TimeSpan.FromHours(3);

    /// <summary>
    /// Every field the demo fills. Network is left to <see cref="DemoNetwork.AddProcessTraffic"/>; the expensive GUI
    /// object counts are included, as a Windows machine with the column shown would report them.
    /// </summary>
    public const ProcessFields Fields = ProcessFields.CpuTime | ProcessFields.WorkingSet | ProcessFields.PrivateBytes |
        ProcessFields.ThreadCount | ProcessFields.HandleCount | ProcessFields.IoBytes | ProcessFields.StartTime |
        ProcessFields.ParentProcessId | ProcessFields.PeakWorkingSet | ProcessFields.PageFaults |
        ProcessFields.CommitBytes | ProcessFields.PoolBytes | ProcessFields.BasePriority | ProcessFields.SessionId |
        ProcessFields.IoOther | ProcessFields.IoOperations | ProcessFields.Status | ProcessFields.GuiObjects |
        ProcessFields.Gpu;

    // Name, process count, first pid, share of total CPU, memory in GiB (from the mockup), then the demo's extras:
    // GPU use of the main process (%) and its engine, a GUI application (USER/GDI objects), memory that keeps growing.
    private static readonly (string Name, int Count, int Pid, double CpuShare, double MemoryGiB, double Gpu,
        string? Engine, bool Gui, bool Grows)[] Applications =
    [
        ("Unity Editor", 4, 27416, 0.34, 9.8, 31, "3D", true, true),
        ("Rider", 3, 18636, 0.14, 5.2, 1.5, "3D", true, false),
        ("dotnet", 2, 30314, 0.11, 1.4, 0, null, false, true),
        ("Firefox", 12, 5302, 0.08, 4.1, 6, "VideoDecode", true, false),
        ("kwin_wayland", 1, 1482, 0.05, 0.4, 9, "3D", true, false),
        ("git", 1, 41822, 0.04, 0.1, 0, null, false, false),
        ("Xwayland", 1, 1510, 0.03, 0.2, 1.2, "3D", true, false),
        ("plasmashell", 1, 1644, 0.025, 0.6, 2.4, "3D", true, false),
        ("pipewire", 3, 1398, 0.02, 0.1, 0, null, false, false),
        ("Steam", 6, 8120, 0.02, 1.1, 0.6, "Copy", true, false),
        ("helm", 1, 44710, 0.012, 0.1, 0.4, "3D", true, false),
        ("systemd-journald", 1, 512, 0.01, 0.1, 0, null, false, false),
        ("Bitwarden", 4, 9204, 0.008, 0.5, 0.2, "3D", true, false),
        ("dockerd", 1, 1122, 0.008, 0.3, 0, null, false, false),
        ("NetworkManager", 1, 904, 0.004, 0.02, 0, null, false, false),
        ("sshd", 1, 1012, 0.002, 0.01, 0, null, false, false),
    ];

    /// <summary>Total processes in the snapshot, as in the mockup's status bar.</summary>
    public const int TotalProcesses = 412;

    /// <summary>Builds a snapshot for a moment with total CPU <paramref name="cpuPercent"/>.</summary>
    public static ProcessSnapshot Create(DateTimeOffset time, double cpuPercent, double ageSeconds)
    {
        var processes = new List<ProcessInfo>(TotalProcesses);
        var start = time.UtcDateTime.Ticks - Uptime.Ticks;
        foreach (var app in Applications)
        {
            for (var i = 0; i < app.Count; i++)
            {
                // The first process of a group is the main one: most CPU and memory, started first.
                var weight = app.Count == 1 ? 1 : i == 0 ? 0.55 : 0.45 / (app.Count - 1);
                var pid = app.Pid + i * 7;
                var jitter = 1 + 0.15 * (SyntheticSignals.Noise(ageSeconds / 3, app.Pid + i) - 0.5);
                var cpu = app.CpuShare * cpuPercent * weight * jitter;
                var facts = new Facts(app.Name, i, app.Gui, app.Grows && i == 0, i == 0 ? app.Gpu : app.Gpu * 0.1,
                    app.Engine, i == 0 ? 2.2 * app.MemoryGiB / 9.8 * GiB : 0);
                processes.Add(Create(pid, 1, start + i * TimeSpan.TicksPerSecond, app.Name, cpu,
                    app.MemoryGiB * GiB * weight, 18 + (app.Pid + i) % 40, ageSeconds, CommandLineOf(app.Name, i),
                    facts));
            }
        }

        var filler = 0;
        while (processes.Count < TotalProcesses)
        {
            var pid = 2000 + filler * 13;
            var name = FillerName(filler);
            processes.Add(Create(pid, 1, start - TimeSpan.TicksPerHour, name,
                0.02 * SyntheticSignals.Hash(pid), (2 + 40 * SyntheticSignals.Hash(pid + 1)) * 1024 * 1024,
                1 + (int)(5 * SyntheticSignals.Hash(pid + 2)), ageSeconds,
                // Kernel threads have no command line, as on a real machine.
                name.StartsWith("kworker", StringComparison.Ordinal) ? null : "/usr/bin/" + name,
                new Facts(name, filler, Gui: false, Grows: false, Gpu: 0, Engine: null, GpuDedicated: 0)));
            filler++;
        }

        return new ProcessSnapshot(time, Fields, processes);
    }

    /// <summary>Per-application facts beyond the mockup's list.</summary>
    private readonly record struct Facts(string Name, int Index, bool Gui, bool Grows, double Gpu, string? Engine,
        double GpuDedicated);

    /// <summary>
    /// A process with plausible values: resident memory a little above private (shared pages), about a dozen handles
    /// per thread, I/O that follows its CPU load (writes about a third of reads), and the extended values derived the
    /// same way (CPU time from load and age, peaks above the current values, memory that mostly holds steady with a
    /// few processes growing or shrinking).
    /// </summary>
    private static ProcessInfo Create(int pid, int parent, long startTicks, string name, double cpu, double memory,
        int threads, double ageSeconds, string? commandLine, Facts facts)
    {
        var handles = threads * 12 + (int)(40 * SyntheticSignals.Hash(pid + 3));
        var io = cpu * 180_000 * (0.6 + 0.8 * SyntheticSignals.Noise(ageSeconds / 5, pid + 4));
        var system = IsSystem(name);
        var trend = SyntheticSignals.Noise(ageSeconds / 4, pid + 9) - 0.5;
        var privateDelta = facts.Grows
            ? memory * (0.0012 + 0.0016 * SyntheticSignals.Noise(ageSeconds / 3, pid + 10))
            : memory > 200 * MiB
                ? memory * 0.003 * trend
                : 160 * 1024 * trend;
        var gpu = facts.Gpu > 0
            ? facts.Gpu * (0.75 + 0.5 * SyntheticSignals.Noise(ageSeconds / 2, pid + 11))
            : 0;
        var extended = new ProcessExtendedInfo
        {
            CpuTime = TimeSpan.FromSeconds(cpu / 100 * LogicalProcessors * Uptime.TotalSeconds * 0.8 +
                600 * SyntheticSignals.Hash(pid + 5)),
            PeakWorkingSetBytes = (ulong)(memory * 1.12 * (1.15 + 0.5 * SyntheticSignals.Hash(pid + 6))),
            PrivateBytesDelta = (long)privateDelta,
            WorkingSetDelta = (long)(privateDelta * 1.1),
            PageFaultRate = cpu * 420 + 30 * SyntheticSignals.Noise(ageSeconds / 2, pid + 12),
            CommitBytes = (ulong)(memory * 1.18),
            PagedPoolBytes = (ulong)((0.15 + 1.6 * SyntheticSignals.Hash(pid + 7)) * MiB),
            NonPagedPoolBytes = (ulong)((12 + 180 * SyntheticSignals.Hash(pid + 8)) * 1024),
            BasePriority = system ? -5 : name is "pipewire" or "kwin_wayland" ? -11 : 0,
            SessionId = system ? 0 : 2,
            IoOtherRate = io * 0.08,
            IoReadOperationRate = io / 24_576,
            IoWriteOperationRate = io * 0.35 / 16_384,
            IoOtherOperationRate = io / 65_536 + (cpu > 0.5 ? 3 : 0),
            // One idle helper is stopped, as a debugger or job control leaves one.
            Status = name == "gvfsd" && facts.Index == 11 ? Core.Processes.ProcessStatus.Suspended
                : Core.Processes.ProcessStatus.Running,
            GdiObjects = facts.Gui ? 120 + (int)(1400 * SyntheticSignals.Hash(pid + 13)) / (facts.Index + 1) : 0,
            UserObjects = facts.Gui ? 40 + (int)(600 * SyntheticSignals.Hash(pid + 14)) / (facts.Index + 1) : 0,
            GpuPercent = gpu,
            GpuEngine = gpu > 0 ? facts.Engine : null,
            GpuDedicatedBytes = (ulong)facts.GpuDedicated,
            GpuSharedBytes = facts.Gpu > 0 ? (ulong)((8 + 90 * SyntheticSignals.Hash(pid + 15)) * MiB) : 0,
            IsElevated = system,
            // Steam's client is still a 32-bit program.
            Architecture = name == "Steam" ? ProcessArchitecture.X86 : ProcessArchitecture.X64,
            Description = DescriptionOf(name),
            // Daemons started at boot belong to no login; the desktop's processes to the demo user's session.
            SessionUserName = system ? null : "demo",
            Services = UnitOf(name, system),
        };

        return new ProcessInfo(pid, parent, startTicks, name, "/usr/bin/" + name, system ? "root" : "demo",
            name.ToUpperInvariant(), cpu, (ulong)(memory * 1.12), (ulong)memory, threads, handles, io, io * 0.35,
            commandLine, Extended: extended);
    }

    private static bool IsSystem(string name) => name is "systemd-journald" or "dockerd" or "NetworkManager" or "sshd"
        or "systemd" or "udisksd" || name.StartsWith("kworker", StringComparison.Ordinal);

    private static string? DescriptionOf(string name) => name switch
    {
        "Unity Editor" => "Unity Editor",
        "Rider" => "JetBrains Rider",
        "dotnet" => ".NET Host",
        "Firefox" => "Mozilla Firefox",
        "kwin_wayland" => "KWin Wayland compositor",
        "git" => "Git",
        "Xwayland" => "X server for Wayland",
        "plasmashell" => "Plasma desktop shell",
        "pipewire" => "PipeWire media server",
        "Steam" => "Steam Client Bootstrapper",
        "helm" => "HELM system monitor",
        "Bitwarden" => "Bitwarden",
        "dockerd" => "Docker daemon",
        "sshd" => "OpenSSH server",
        _ => null,
    };

    /// <summary>The systemd unit a Linux desktop would show: kernel threads have none.</summary>
    private static string? UnitOf(string name, bool system) => name switch
    {
        _ when name.StartsWith("kworker", StringComparison.Ordinal) => null,
        "systemd" => "init.scope",
        "dbus-daemon" or "pipewire" or "gvfsd" => name + ".service",
        _ when system => name + ".service",
        _ => "app-" + name.Replace(' ', '-').ToLowerInvariant() + ".scope",
    };

    private static string CommandLineOf(string name, int index) => name switch
    {
        "Unity Editor" => index == 0 ? "/opt/unity/Editor/Unity -projectPath /home/demo/projects/helm-game"
            : "/opt/unity/Editor/Unity -batchmode -worker " + index.ToString(CultureInfo.InvariantCulture),
        "Rider" => "/opt/rider/bin/rider /home/demo/projects/helm/HELM.slnx",
        "dotnet" => "/usr/bin/dotnet build HELM.slnx --artifacts-path artifacts/demo",
        "Firefox" => index == 0 ? "/usr/lib/firefox/firefox" : "/usr/lib/firefox/firefox -contentproc -isForBrowser",
        "git" => "/usr/bin/git fetch --all --prune",
        _ => "/usr/bin/" + name,
    };

    private static string FillerName(int index) => (index % 6) switch
    {
        0 => "kworker/" + index.ToString(CultureInfo.InvariantCulture),
        1 => "systemd",
        2 => "bash",
        3 => "dbus-daemon",
        4 => "udisksd",
        _ => "gvfsd",
    };
}
