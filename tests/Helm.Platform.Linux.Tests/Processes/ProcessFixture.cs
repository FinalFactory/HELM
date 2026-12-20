using Helm.Platform.Linux.Processes;

namespace Helm.Platform.Linux.Tests.Processes;

/// <summary>
/// The procfs tree captured in the .NET SDK container (Ubuntu 24.04, kernel 6.18 WSL2, 2026-10-10) with
/// <c>Fixtures/processes/capture.sh</c>: bash as pid 1, a sleep renamed "my (weird) proc" (8), bash copied to
/// "a-very-long-process-name" (10, comm cut to 15 bytes), sleep as nobody (11, its io was not readable even as root
/// without CAP_SYS_PTRACE, so the fixture has none), sleep (12) and its zombie child (15). <c>proc/stat</c> keeps
/// the captured lines except the long intr/softirq lines.
/// </summary>
internal sealed class ProcessFixture : IDisposable
{
    /// <summary>btime of the captured <c>proc/stat</c>.</summary>
    public const long BootTimeUnixSeconds = 1791608709;

    private ProcessFixture(string root)
    {
        Root = root;
        Options = OptionsFor(root);
    }

    public string Root { get; }

    public LinuxPlatformOptions Options { get; }

    /// <summary>The clock of the capture: USER_HZ 100, 4 KiB pages.</summary>
    public static ProcClock Clock { get; } = new(BootTimeUnixSeconds, 100, 4096);

    /// <summary>Options pointing at the captured tree in place (read-only use).</summary>
    public static LinuxPlatformOptions Captured() => OptionsFor(CapturedRoot);

    /// <summary>A writable copy, for tests that make processes appear, vanish or change.</summary>
    public static ProcessFixture CopyOfCaptured()
    {
        var root = Path.Combine(Path.GetTempPath(), "helm-linux-processes-" + Guid.NewGuid().ToString("N"));
        foreach (var file in Directory.EnumerateFiles(CapturedRoot, "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(root, Path.GetRelativePath(CapturedRoot, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target);
        }

        return new ProcessFixture(root);
    }

    /// <summary>UTC ticks of a start time in clock ticks after the captured boot.</summary>
    public static long StartTicks(ulong clockTicks) =>
        DateTimeOffset.FromUnixTimeSeconds(BootTimeUnixSeconds).UtcTicks + (long)clockTicks * 100_000;

    public string PathOf(string relativePath) =>
        Path.Combine(Root, relativePath.Replace('/', Path.DirectorySeparatorChar));

    public void Write(string relativePath, string content)
    {
        var path = PathOf(relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content.ReplaceLineEndings("\n"));
    }

    public void DeleteProcess(int pid) => Directory.Delete(PathOf("proc/" + pid), recursive: true);

    public void Dispose()
    {
        try
        {
            Directory.Delete(Root, recursive: true);
        }
        catch (IOException)
        {
            // Best effort: a leftover temp directory must not fail a test.
        }
    }

    private static string CapturedRoot => Path.Combine(AppContext.BaseDirectory, "Fixtures", "processes", "docker");

    private static LinuxPlatformOptions OptionsFor(string root) => new()
    {
        ProcRoot = Path.Combine(root, "proc"),
        SysRoot = Path.Combine(root, "sys"),
        EtcRoot = Path.Combine(root, "etc"),
        UsrLibRoot = Path.Combine(root, "usr", "lib"),
        RunRoot = Path.Combine(root, "run"),
        HomeDirectory = Path.Combine(root, "home"),
    };
}
