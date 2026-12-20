using System.Text;
using Helm.Core.Processes;
using Helm.Platform.MacOS.Processes;

namespace Helm.Platform.MacOS.Tests.Processes;

public sealed class MacProcessParsingTests
{
    [Fact]
    public void Procargs_buffer_is_allocated_once_and_reused()
    {
        // Regression: GetCommandLine allocated a fresh KERN_ARGMAX (1 MiB) buffer for every new process.
        var buffers = new ProcArgsBuffer(1024 * 1024);
        var first = buffers.Get();
        var before = GC.GetAllocatedBytesForCurrentThread();

        for (var i = 0; i < 100; i++)
        {
            Assert.Same(first, buffers.Get());
        }

        Assert.Equal(before, GC.GetAllocatedBytesForCurrentThread());
        Assert.Equal(1024 * 1024, first!.Length);
        // Unknown KERN_ARGMAX: no buffer, so no command lines rather than a guessed size.
        Assert.Null(new ProcArgsBuffer(0).Get());
    }

    [Theory]
    [InlineData(true, 501u, true)]
    [InlineData(true, 0u, true)]
    [InlineData(false, 0u, true)]
    [InlineData(false, 501u, false)] // another user's process without root: the same-user check fails anyway
    public void Procargs_are_only_read_when_the_same_user_check_can_pass(bool taskInfoReadable, uint euid,
        bool expected) =>
        Assert.Equal(expected, ProcArgsBuffer.CanRead(taskInfoReadable, euid));

    [Fact]
    public void Procargs2_buffer_yields_the_arguments_without_path_and_environment()
    {
        var buffer = Procargs(3, "/Applications/Some App.app/Contents/MacOS/Some App", padding: 7,
            "/Applications/Some App.app/Contents/MacOS/Some App", "--flag", "two words", "HOME=/Users/x", "PATH=/bin");

        Assert.Equal("/Applications/Some App.app/Contents/MacOS/Some App --flag two words",
            MacProcArgs.JoinArguments(buffer));
    }

    [Fact]
    public void Procargs2_without_padding_or_environment_parses()
    {
        Assert.Equal("ls -l", MacProcArgs.JoinArguments(Procargs(2, "/bin/ls", padding: 0, "ls", "-l")));
        // argc larger than what follows (truncated buffer): what is there is returned.
        Assert.Equal("ls", MacProcArgs.JoinArguments(Procargs(5, "/bin/ls", padding: 1, "ls")));
    }

    [Theory]
    [InlineData(new byte[0])]
    [InlineData(new byte[] { 1, 0 })]
    [InlineData(new byte[] { 0, 0, 0, 0, (byte)'/', 0, (byte)'x', 0 })] // argc 0
    [InlineData(new byte[] { 1, 0, 0, 0, (byte)'/', (byte)'b' })] // path never terminated
    [InlineData(new byte[] { 1, 0, 0, 0, (byte)'/', 0, 0, 0 })] // nothing after the padding
    [InlineData(new byte[] { 0xFF, 0xFF, 0xFF, 0xFF, (byte)'/', 0, (byte)'x', 0 })] // negative argc
    public void Malformed_procargs2_gives_no_command_line(byte[] buffer) =>
        Assert.Null(MacProcArgs.JoinArguments(buffer));

    [Fact]
    public void Mach_time_converts_apple_silicon_and_intel_units()
    {
        // Apple Silicon: 125/3 ns per unit, so 24 000 000 units are one second.
        Assert.Equal((ulong)TimeSpan.TicksPerSecond, new MachTime(125, 3).ToTimeSpanTicks(24_000_000));
        // Intel: nanoseconds.
        Assert.Equal((ulong)TimeSpan.TicksPerSecond, new MachTime(1, 1).ToTimeSpanTicks(1_000_000_000));
        Assert.Equal(0UL, new MachTime(1, 1).ToTimeSpanTicks(99));
        Assert.Throws<ArgumentOutOfRangeException>(() => new MachTime(0, 1));
    }

    [Fact]
    public void Start_time_is_the_utc_timeval()
    {
        var expected = new DateTime(2026, 10, 10, 12, 0, 0, DateTimeKind.Utc).AddTicks(1234560);
        var seconds = (ulong)new DateTimeOffset(expected).ToUnixTimeSeconds();

        Assert.Equal(expected.Ticks, ProcessStartTime.FromTimeval(seconds, 123456));
    }

    [Fact]
    [System.Runtime.Versioning.SupportedOSPlatform("macos")] // Pure mapping; the attribute only satisfies CA1416.
    public void Nice_values_match_linux()
    {
        Assert.Equal(19, MacProcessControl.NiceValue(ProcessPriority.Idle));
        Assert.Equal(10, MacProcessControl.NiceValue(ProcessPriority.BelowNormal));
        Assert.Equal(0, MacProcessControl.NiceValue(ProcessPriority.Normal));
        Assert.Equal(-5, MacProcessControl.NiceValue(ProcessPriority.AboveNormal));
        Assert.Equal(-10, MacProcessControl.NiceValue(ProcessPriority.High));
        Assert.Equal(MacProcessControl.ExitedMessage, MacProcessControl.Describe(LibProc.ESrch, "ended"));
        Assert.Contains("another user", MacProcessControl.Describe(LibProc.EPerm, "ended"), StringComparison.Ordinal);
    }

    private static byte[] Procargs(int argc, string path, int padding, params string[] strings)
    {
        var bytes = new List<byte>(BitConverter.GetBytes(argc));
        bytes.AddRange(Encoding.UTF8.GetBytes(path));
        bytes.Add(0);
        bytes.AddRange(new byte[padding]);
        foreach (var text in strings)
        {
            bytes.AddRange(Encoding.UTF8.GetBytes(text));
            bytes.Add(0);
        }

        return [.. bytes];
    }
}
