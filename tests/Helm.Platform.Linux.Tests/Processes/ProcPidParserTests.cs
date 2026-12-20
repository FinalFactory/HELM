using System.Text;
using Helm.Platform.Linux.Processes;

namespace Helm.Platform.Linux.Tests.Processes;

public sealed class ProcPidParserTests
{
    private const string WeirdStat =
        "8 (my (weird) proc) S 1 1 1 0 -1 4194304 108 0 0 0 0 0 0 0 20 0 1 0 5581240 2768896 340 " +
        "18446744073709551615 97417290911744 97417290925745 140726737506928 0 0 0 0 6 0 1 0 0 17 5 0 0 0 0 0\n";

    [Fact]
    public void Stat_with_parentheses_and_spaces_in_the_name_parses_from_the_last_parenthesis()
    {
        Assert.True(ProcPidParser.TryParseStat(Bytes(WeirdStat), out var stat));

        Assert.Equal(8, stat.ProcessId);
        Assert.Equal((byte)'S', stat.State);
        Assert.Equal(1, stat.ParentProcessId);
        Assert.Equal(1, stat.ThreadCount);
        Assert.Equal(5581240UL, stat.StartTicks);
        Assert.Equal(340UL, stat.ResidentPages);
        Assert.Equal("my (weird) proc", Encoding.UTF8.GetString(ProcPidParser.CommandName(Bytes(WeirdStat))));
    }

    [Fact]
    public void Stat_gives_session_faults_and_virtual_size()
    {
        // pgrp 1234, session 1200, tty 0, tpgid -1, flags 4194304, minflt 50, cminflt 7, majflt 3, cmajflt 9.
        const string stat = "1234 (worker) T 1 1234 1200 0 -1 4194304 50 7 3 9 11 12 0 0 20 -5 4 0 900 " +
            "8388608 33 18446744073709551615 0 0 0 0 0 0 0 0 0 0 0 0 17 3 0 0 0 0 0\n";

        Assert.True(ProcPidParser.TryParseStat(Bytes(stat), out var parsed));

        Assert.Equal(1200, parsed.SessionId);
        Assert.Equal(50UL, parsed.MinorFaults);
        Assert.Equal(3UL, parsed.MajorFaults);
        Assert.Equal(11UL, parsed.UserTicks);
        Assert.Equal(12UL, parsed.SystemTicks);
        Assert.Equal(-5, parsed.Nice);
        Assert.Equal(4, parsed.ThreadCount);
        Assert.Equal(900UL, parsed.StartTicks);
        Assert.Equal(8388608UL, parsed.VirtualBytes);
        Assert.Equal(33UL, parsed.ResidentPages);
        Assert.True(parsed.IsStopped);
        Assert.False(parsed.IsZombie);
    }

    [Fact]
    public void Io_gives_system_call_counts_and_judges_them_separately()
    {
        var io = "rchar: 3194614\nwchar: 2973142\nsyscr: 313\nsyscw: 22\nread_bytes: 4926\nwrite_bytes: 1486848\n";
        Assert.True(ProcPidParser.TryParseIo(Bytes(io), out PidIo values));
        Assert.Equal(313UL, values.ReadCalls);
        Assert.Equal(22UL, values.WriteCalls);
        Assert.True(values.HasCalls);
        Assert.Equal(4926UL, values.ReadBytes);

        // Without task I/O accounting (only the xacct counters): no bytes, but the calls are real.
        Assert.False(ProcPidParser.TryParseIo("rchar: 1\nwchar: 2\nsyscr: 3\nsyscw: 4\n"u8, out values));
        Assert.True(values.HasCalls);
        Assert.Equal(3UL, values.ReadCalls);

        // A malformed byte line invalidates the bytes, not the calls; a malformed call line the calls only.
        Assert.False(ProcPidParser.TryParseIo("syscr: 3\nsyscw: 4\nread_bytes: x\nwrite_bytes: 2\n"u8, out values));
        Assert.True(values.HasCalls);
        Assert.Equal(0UL, values.WriteBytes);
        Assert.True(ProcPidParser.TryParseIo("syscr: x\nsyscw: 4\nread_bytes: 1\nwrite_bytes: 2\n"u8, out values));
        Assert.False(values.HasCalls);
    }

    [Fact]
    public void Status_gives_the_peak_resident_set()
    {
        var status = "Name:\tbash\nVmPeak:\t    4332 kB\nVmSize:\t    4332 kB\nVmHWM:\t    3484 kB\nVmRSS:\t 3484 kB\n";
        Assert.True(ProcPidParser.TryParsePeakResident(Bytes(status), out var peak));
        Assert.Equal(3484UL * 1024, peak);

        // Kernel threads and zombies have no Vm* lines; another unit or a bad number is rejected.
        Assert.False(ProcPidParser.TryParsePeakResident("Name:\tkthreadd\nState:\tS (sleeping)\n"u8, out _));
        Assert.False(ProcPidParser.TryParsePeakResident("VmHWM:\t 12 MB\n"u8, out _));
        Assert.False(ProcPidParser.TryParsePeakResident("VmHWM:\t x kB\n"u8, out _));
        Assert.False(ProcPidParser.TryParsePeakResident("VmHWM:\t 18446744073709551615 kB\n"u8, out _));
    }

    [Fact]
    public void Name_that_imitates_the_following_fields_does_not_shift_them()
    {
        // A comm of "x) R 99 (y" is legal: the kernel does not escape it.
        const string stat = "4242 (x) R 99 (y) S 7 4242 4242 0 -1 4194304 10 0 0 0 1234 567 0 0 20 5 9 0 777 100 55\n";

        Assert.True(ProcPidParser.TryParseStat(Bytes(stat), out var parsed));

        Assert.Equal(4242, parsed.ProcessId);
        Assert.Equal((byte)'S', parsed.State);
        Assert.Equal(7, parsed.ParentProcessId);
        Assert.Equal(1234UL, parsed.UserTicks);
        Assert.Equal(567UL, parsed.SystemTicks);
        Assert.Equal(5, parsed.Nice);
        Assert.Equal(9, parsed.ThreadCount);
        Assert.Equal(777UL, parsed.StartTicks);
        Assert.Equal(55UL, parsed.ResidentPages);
        Assert.Equal("x) R 99 (y", Encoding.UTF8.GetString(ProcPidParser.CommandName(Bytes(stat))));
    }

    [Fact]
    public void Negative_nice_and_kernel_thread_fields_parse()
    {
        const string stat = "2 (kthreadd) S 0 0 0 0 -1 2129984 0 0 0 0 0 7 0 0 0 -20 1 0 2 0 0 " +
            "18446744073709551615 0 0 0 0 0 0 0 2147483647 0 1 0 0 0 0 0 0 0 0 0 0 0 0 0 0 0\n";

        Assert.True(ProcPidParser.TryParseStat(Bytes(stat), out var parsed));

        Assert.Equal(0, parsed.ParentProcessId);
        Assert.Equal(-20, parsed.Nice);
        Assert.Equal(7UL, parsed.SystemTicks);
        Assert.Equal(0UL, parsed.ResidentPages);
    }

    [Theory]
    [InlineData("")]
    [InlineData("\n")]
    [InlineData("12 (cut")]
    [InlineData("(no pid) S 1")]
    [InlineData("0 (zero) S 1 1 1 0 -1 0 0 0 0 0 1 2 0 0 20 0 1 0 5 6 7")]
    [InlineData("12 (short) S 1 1 1 0 -1 0 0 0 0 0 1 2")]
    [InlineData("12 (bad) S x 1 1 0 -1 0 0 0 0 0 1 2 0 0 20 0 1 0 5 6 7")]
    [InlineData("12 (state) SS 1 1 1 0 -1 0 0 0 0 0 1 2 0 0 20 0 1 0 5 6 7")]
    public void Malformed_stat_is_rejected(string content) =>
        Assert.False(ProcPidParser.TryParseStat(Bytes(content), out _));

    [Fact]
    public void Statm_gives_resident_and_shared_pages()
    {
        Assert.True(ProcPidParser.TryParseStatm("1083 871 804 239 0 109 0\n"u8, out var resident, out var shared));
        Assert.Equal(871UL, resident);
        Assert.Equal(804UL, shared);

        Assert.False(ProcPidParser.TryParseStatm("1083\n"u8, out _, out _));
        Assert.False(ProcPidParser.TryParseStatm(""u8, out _, out _));
    }

    [Fact]
    public void Io_reads_storage_bytes_not_rchar()
    {
        var io = "rchar: 3194614\nwchar: 2973142\nsyscr: 313\nsyscw: 22\nread_bytes: 4926\nwrite_bytes: 1486848\n" +
            "cancelled_write_bytes: 0\n";

        Assert.True(ProcPidParser.TryParseIo(Bytes(io), out var read, out var write));
        Assert.Equal(4926UL, read);
        Assert.Equal(1486848UL, write);
    }

    [Theory]
    [InlineData("")]
    [InlineData("rchar: 1\nwchar: 2\n")] // Kernel without CONFIG_TASK_IO_ACCOUNTING.
    [InlineData("read_bytes: 1\n")]
    [InlineData("read_bytes: x\nwrite_bytes: 2\n")]
    public void Io_without_both_storage_lines_is_rejected(string content) =>
        Assert.False(ProcPidParser.TryParseIo(Bytes(content), out _, out _));

    [Fact]
    public void Io_with_windows_line_endings_still_parses()
    {
        // Fixture files may be checked out with CRLF.
        Assert.True(ProcPidParser.TryParseIo("read_bytes: 7\r\nwrite_bytes: 8\r\n"u8, out var read, out var write));
        Assert.Equal(7UL, read);
        Assert.Equal(8UL, write);
    }

    [Fact]
    public void Status_gives_the_effective_uid()
    {
        var status = "Name:\tsleep\nUmask:\t0022\nState:\tS (sleeping)\n" +
            "Uid:\t1000\t65534\t65534\t65534\nGid:\t0\t0\t0\t0\n";

        Assert.True(ProcPidParser.TryParseEffectiveUid(Bytes(status), out var uid));
        Assert.Equal(65534u, uid);
        Assert.False(ProcPidParser.TryParseEffectiveUid("Name:\tx\n"u8, out _));
        Assert.False(ProcPidParser.TryParseEffectiveUid("Uid:\t1000\n"u8, out _));
    }

    [Fact]
    public void Login_uid_is_the_user_who_logged_in_and_unset_is_not_a_user()
    {
        Assert.True(ProcPidParser.TryParseLoginUid("1000"u8, out var uid));
        Assert.Equal(1000u, uid);
        Assert.True(ProcPidParser.TryParseLoginUid("0\n"u8, out uid));
        Assert.Equal(0u, uid);

        // (uid_t)-1: the process descends from no login (daemons started at boot).
        Assert.False(ProcPidParser.TryParseLoginUid("4294967295"u8, out _));
        Assert.False(ProcPidParser.TryParseLoginUid(""u8, out _));
        Assert.False(ProcPidParser.TryParseLoginUid("abc"u8, out _));
    }

    [Theory]
    [InlineData("0::/system.slice/sshd.service\n", "sshd.service")]
    [InlineData("0::/user.slice/user-1000.slice/session-2.scope\n", "session-2.scope")]
    [InlineData("0::/user.slice/user-1000.slice/user@1000.service/app.slice/app-org.kde.konsole-4242.scope\n",
        "app-org.kde.konsole-4242.scope")]
    [InlineData("0::/system.slice/docker.service/sub\n", "docker.service")]
    [InlineData("0::/init.scope\n", "init.scope")]
    [InlineData("12:pids:/\n1:name=systemd:/system.slice/cron.service\n0::/\n", "cron.service")]
    [InlineData("0::/\n", null)]
    [InlineData("0::/user.slice\n", null)]
    [InlineData("", null)]
    public void Systemd_unit_is_the_innermost_service_or_scope_of_the_cgroup(string cgroup, string? unit) =>
        Assert.Equal(unit, ProcPidParser.SystemdUnit(Bytes(cgroup)));

    [Fact]
    public void Command_line_joins_arguments_with_spaces()
    {
        Assert.Equal("/tmp/a-very-long-process-name -c sleep 600; true two words",
            ProcPidParser.JoinCommandLine("/tmp/a-very-long-process-name\0-c\0sleep 600; true\0two words\0"u8));
        Assert.Equal("nginx: worker process", ProcPidParser.JoinCommandLine("nginx: worker process"u8));
        Assert.Null(ProcPidParser.JoinCommandLine(""u8));
        Assert.Null(ProcPidParser.JoinCommandLine("\0"u8));
        Assert.Equal("a", Encoding.UTF8.GetString(ProcPidParser.FirstArgument("a\0b\0"u8)));
        Assert.Equal("ab", Encoding.UTF8.GetString(ProcPidParser.FirstArgument("ab"u8)));
    }

    [Fact]
    public void Passwd_maps_uids_to_the_first_name()
    {
        var users = ProcPidParser.ParsePasswd(
            "root:x:0:0:root:/root:/bin/bash\r\n# comment\n+nis\nbroken\nnobody:x:65534:65534::/:/sbin/nologin\n" +
            "toor:x:0:0::/root:/bin/sh\nbad:x:-1:0::/:/bin/sh\n");

        Assert.Equal(2, users.Count);
        Assert.Equal("root", users[0]);
        Assert.Equal("nobody", users[65534]);
    }

    [Theory]
    [InlineData("1", 1)]
    [InlineData("4194304", 4194304)]
    [InlineData("2147483647", 2147483647)]
    public void Process_directory_names_parse(string name, int expected)
    {
        Assert.True(ProcDirectory.TryParseProcessId(Bytes(name), out var pid));
        Assert.Equal(expected, pid);
    }

    [Theory]
    [InlineData("")]
    [InlineData("self")]
    [InlineData("thread-self")]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("+1")]
    [InlineData("12a")]
    [InlineData("2147483648")]
    [InlineData("99999999999")]
    public void Other_directory_names_are_not_processes(string name) =>
        Assert.False(ProcDirectory.TryParseProcessId(Bytes(name), out _));

    [Theory]
    [InlineData("bash", "/usr/bin/bash", "bash", "bash")]
    [InlineData("a-very-long-pro", null, "/tmp/a-very-long-process-name", "a-very-long-process-name")]
    [InlineData("a-very-long-pro", "/opt/a-very-long-process-name (deleted)", null, "a-very-long-process-name")]
    [InlineData("kworker/u64:2-e", null, null, "kworker/u64:2-e")]
    [InlineData("gnome-shell-cal", "/usr/libexec/other", "x", "gnome-shell-cal")]
    public void Cut_names_are_completed_only_from_a_matching_file_name(string comm, string? exe, string? argument0,
        string expected) =>
        Assert.Equal(expected, LinuxProcessSource.ChooseName(comm, exe, argument0));

    private static byte[] Bytes(string text) => Encoding.UTF8.GetBytes(text);
}
