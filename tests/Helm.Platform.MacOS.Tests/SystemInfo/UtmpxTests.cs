using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Helm.Core.Platform;
using Helm.Core.SystemInfo;
using Helm.Platform.MacOS.SystemInfo;

namespace Helm.Platform.MacOS.Tests.SystemInfo;

/// <summary>
/// Pins <see cref="Utmpx"/> to <c>struct utmpx</c> from apple-oss-distributions/Libc include/utmpx.h
/// (<c>_UTX_USERSIZE</c> 256, <c>_UTX_IDSIZE</c> 4, <c>_UTX_LINESIZE</c> 32, <c>_UTX_HOSTSIZE</c> 256, 64-bit
/// <c>struct timeval</c>): 640 bytes, also <c>Utmpx</c> in golang.org/x/sys unix/ztypes_darwin_arm64.go.
/// </summary>
public sealed unsafe class UtmpxTests
{
    [Theory]
    [InlineData(nameof(Utmpx.User), 0)]
    [InlineData(nameof(Utmpx.Id), 256)]
    [InlineData(nameof(Utmpx.Line), 260)]
    [InlineData(nameof(Utmpx.Pid), 292)]
    [InlineData(nameof(Utmpx.Type), 296)]
    [InlineData(nameof(Utmpx.Time), 304)]
    [InlineData(nameof(Utmpx.Host), 320)]
    [InlineData(nameof(Utmpx.Pad), 576)]
    public void Utmpx_matches_header(string field, int offset) =>
        Assert.Equal(offset, (int)Marshal.OffsetOf<Utmpx>(field));

    [Fact]
    public void Utmpx_size_matches_header()
    {
        Assert.Equal(640, Unsafe.SizeOf<Utmpx>());
        Assert.Equal(640, Marshal.SizeOf<Utmpx>());
    }

    [Fact]
    public void User_process_record_becomes_a_session()
    {
        var record = Record(Utmpx.UserProcess, "alice", "ttys003", "203.0.113.7", 1760000000, 500000);

        var session = UtmpxConverter.ToSession(in record);

        Assert.Equal(new UserSession("alice", "203.0.113.7", 3, "Active", "ttys003",
            DateTimeOffset.FromUnixTimeSeconds(1760000000).AddTicks(5_000_000)), session);
    }

    [Fact]
    public void Console_session_has_no_number_or_host_and_other_types_are_skipped()
    {
        var console = UtmpxConverter.ToSession(Record(Utmpx.UserProcess, "bob", "console", "", 1760000000, 0))!;

        Assert.Null(console.SessionId);
        Assert.Null(console.Domain);
        Assert.Equal("console", console.Terminal);
        Assert.Null(UtmpxConverter.ToSession(Record(8, "carol", "ttys001", "", 1, 0))); // DEAD_PROCESS
        Assert.Null(UtmpxConverter.ToSession(Record(2, "reboot", "~", "", 1, 0))); // BOOT_TIME
        Assert.Null(UtmpxConverter.ToSession(Record(Utmpx.UserProcess, "", "ttys002", "", 1, 0)));
        Assert.Null(UtmpxConverter.ToSession(Record(Utmpx.UserProcess, "dan", "ttys004", "", 0, 0))!.LogonTime);
    }

    [Fact]
    public void A_user_name_filling_the_whole_field_is_read_without_a_terminator()
    {
        var name = new string('n', Utmpx.UserSize);

        Assert.Equal(name, UtmpxConverter.ToSession(Record(Utmpx.UserProcess, name, "ttys000", "", 1, 0))!.UserName);
    }

    [MacOSFact]
    public void Live_sessions_can_be_read()
    {
        if (OperatingSystem.IsMacOS())
        {
            var sessions = new MacUserSessions().GetSessions();
            Assert.All(sessions, s => Assert.False(string.IsNullOrEmpty(s.UserName)));
        }
    }

    [MacOSFact]
    public void Platform_registers_the_lists_and_explains_what_is_missing()
    {
        if (OperatingSystem.IsMacOS())
        {
            using var services = PlatformBuilder.Build(new MacOSPlatform());
            Assert.True(services.Has<IServiceList>());
            Assert.True(services.Has<IStartupItems>());
            Assert.True(services.Has<IUserSessions>());
            Assert.False(services.Has<IServiceControl>());
            Assert.Contains(MacSystemInfo.HangDetectionDiagnostic, services.Diagnostics);
            Assert.NotEmpty(services.Get<IServiceList>()!.GetServices());
        }
    }

    private static Utmpx Record(short type, string user, string line, string host, long seconds, int microseconds)
    {
        var record = default(Utmpx);
        record.Type = type;
        record.Time.Seconds = seconds;
        record.Time.Microseconds = microseconds;
        Encoding.UTF8.GetBytes(user).CopyTo(new Span<byte>(record.User, Utmpx.UserSize));
        Encoding.UTF8.GetBytes(line).CopyTo(new Span<byte>(record.Line, Utmpx.LineSize));
        Encoding.UTF8.GetBytes(host).CopyTo(new Span<byte>(record.Host, Utmpx.HostSize));
        return record;
    }
}
