using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Helm.Core.Network;
using Helm.Platform.Windows.Firewall;
using Xunit.Abstractions;
using static Helm.Platform.Windows.Interop.NativeMethods;

namespace Helm.Platform.Windows.Tests.Firewall;

/// <summary>
/// The firewall. No test adds or removes a rule: changes go through a recording runner, and live tests only read the
/// registry, run read-only netsh commands, and probe the Windows Filtering Platform.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsFirewallTests(ITestOutputHelper output)
{
    private const string App = @"C:\Tools\app.exe";

    [WindowsFact]
    public void Rule_names_follow_the_helm_pattern()
    {
        Assert.Equal("HELM: block app.exe (out)", NetshCommands.RuleName(App, FirewallDirection.Outbound));
        Assert.Equal("HELM: block app.exe (in)", NetshCommands.RuleName(App, FirewallDirection.Inbound));
        Assert.Equal("HELM: block app.exe (in) 2", NetshCommands.RuleName(App, FirewallDirection.Inbound, 2));
    }

    [WindowsFact]
    public void Add_and_delete_arguments_are_exact()
    {
        Assert.Equal(
            "advfirewall firewall add rule name=\"HELM: block app.exe (out)\" dir=out action=block " +
            "program=\"C:\\Tools\\app.exe\" enable=yes",
            NetshCommands.AddBlockRule("HELM: block app.exe (out)", App, FirewallDirection.Outbound));
        Assert.Equal("advfirewall firewall delete rule name=\"HELM: block app.exe (in)\"",
            NetshCommands.DeleteRule("HELM: block app.exe (in)"));
    }

    [WindowsTheory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("app.exe")]
    [InlineData(@"Tools\app.exe")]
    [InlineData(@"\Tools\app.exe")]
    [InlineData(@"C:Tools\app.exe")]
    [InlineData("C:\\Tools\\a\"pp.exe")]
    [InlineData("C:\\Tools\\app.exe\" dir=in action=allow program=\"C:\\x.exe")]
    [InlineData(@"%SystemRoot%\system32\cmd.exe")]
    [InlineData("C:\\Tools\\app.exe\r\nrem")]
    [InlineData("C:\\Tools\\a|pp.exe")]
    [InlineData(@"C:\Tools\missing.exe")]
    public void Program_paths_are_validated_strictly(string? program)
    {
        Assert.False(NetshCommands.TryValidateProgram(program, out _, out var failure,
            static path => path == App));
        Assert.False(string.IsNullOrEmpty(failure));
    }

    [WindowsFact]
    public void A_valid_path_is_normalized()
    {
        Assert.True(NetshCommands.TryValidateProgram(@"C:\Tools\sub\..\app.exe", out var path, out var failure,
            static p => p == App));
        Assert.Null(failure);
        Assert.Equal(App, path);
        Assert.False(NetshCommands.TryValidateProgram(new string('a', 3000), out _, out _, static _ => true));
    }

    [WindowsTheory]
    [InlineData("HELM: block app.exe (out)", true)]
    [InlineData("HELM: block a\"pp.exe (out)", false)]
    [InlineData("Some other rule", false)]
    [InlineData("helm: block app.exe (out)", false)]
    [InlineData("HELM: x\r\n", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void Only_safe_helm_names_can_be_deleted(string? name, bool safe)
    {
        Assert.Equal(safe, NetshCommands.IsSafeName(name));
        if (!safe && name is not null)
        {
            Assert.Throws<ArgumentException>(() => NetshCommands.DeleteRule(name));
            Assert.Throws<ArgumentException>(() => NetshCommands.EnableRule(name));
        }
    }

    [WindowsFact]
    public void Blocking_runs_one_netsh_add_with_the_validated_path()
    {
        var runner = new RecordingRunner();
        var firewall = Firewall(runner, []);

        Assert.True(firewall.TryBlockProgram(@"C:\Tools\.\app.exe", FirewallDirection.Outbound, out var failure));

        Assert.Null(failure);
        Assert.Equal(
            ["advfirewall firewall add rule name=\"HELM: block app.exe (out)\" dir=out action=block program=\"C:\\Tools\\app.exe\" enable=yes"],
            runner.Commands);
    }

    [WindowsFact]
    public void Blocking_an_already_blocked_program_runs_nothing()
    {
        var runner = new RecordingRunner();
        var firewall = Firewall(runner, [HelmRule("HELM: block app.exe (out)", @"c:\tools\APP.exe")]);

        Assert.True(firewall.TryBlockProgram(App, FirewallDirection.Outbound, out var failure));

        Assert.Null(failure);
        Assert.Empty(runner.Commands);
    }

    [WindowsFact]
    public void Blocking_a_program_whose_helm_rule_was_disabled_enables_that_rule()
    {
        var runner = new RecordingRunner();
        var firewall = Firewall(runner,
            [HelmRule("HELM: block app.exe (out)", @"c:\tools\APP.exe") with { Enabled = false }]);

        Assert.True(firewall.TryBlockProgram(App, FirewallDirection.Outbound, out var failure));

        Assert.Null(failure);
        Assert.Equal(["advfirewall firewall set rule name=\"HELM: block app.exe (out)\" new enable=yes"],
            runner.Commands);
    }

    [WindowsFact]
    public void A_disabled_rule_whose_name_another_program_shares_is_not_enabled_by_name()
    {
        var runner = new RecordingRunner();
        var firewall = Firewall(runner,
        [
            HelmRule("HELM: block app.exe (out)", App) with { Enabled = false },
            HelmRule("HELM: block app.exe (out)", @"D:\Other\app.exe"),
        ]);

        Assert.True(firewall.TryBlockProgram(App, FirewallDirection.Outbound, out _));

        Assert.Equal(
            ["advfirewall firewall add rule name=\"HELM: block app.exe (out) 2\" dir=out action=block program=\"C:\\Tools\\app.exe\" enable=yes"],
            runner.Commands);
    }

    [WindowsFact]
    public void A_name_used_for_another_program_gets_a_number_so_removal_stays_precise()
    {
        var runner = new RecordingRunner();
        var firewall = Firewall(runner, [HelmRule("HELM: block app.exe (out)", @"D:\Other\app.exe")]);

        Assert.True(firewall.TryBlockProgram(App, FirewallDirection.Outbound, out _));

        Assert.Equal(
            ["advfirewall firewall add rule name=\"HELM: block app.exe (out) 2\" dir=out action=block program=\"C:\\Tools\\app.exe\" enable=yes"],
            runner.Commands);
    }

    [WindowsFact]
    public void An_invalid_program_never_reaches_netsh()
    {
        var runner = new RecordingRunner();
        var firewall = Firewall(runner, []);

        Assert.False(firewall.TryBlockProgram("C:\\Tools\\app.exe\" action=allow", FirewallDirection.Inbound, out var failure));
        Assert.False(firewall.TryBlockProgram(@"C:\Tools\missing.exe", FirewallDirection.Inbound, out _));

        Assert.NotNull(failure);
        Assert.Empty(runner.Commands);
    }

    [WindowsFact]
    public void Removing_deletes_only_existing_helm_rules()
    {
        var runner = new RecordingRunner();
        var firewall = Firewall(runner,
        [
            HelmRule("HELM: block app.exe (out)", App),
            new FirewallRule("Core Networking", "Core Networking", true, FirewallDirection.Inbound,
                FirewallAction.Allow, null, "Any", null, null, CreatedByHelm: false),
        ]);

        Assert.False(firewall.TryRemoveRule("Core Networking", out var notHelm));
        Assert.False(firewall.TryRemoveRule("HELM: block other.exe (out)", out var missing));
        Assert.True(firewall.TryRemoveRule("HELM: block app.exe (out)", out var failure));

        Assert.Contains("HELM", notHelm, StringComparison.Ordinal);
        Assert.Contains("no HELM rule", missing, StringComparison.Ordinal);
        Assert.Null(failure);
        Assert.Equal(["advfirewall firewall delete rule name=\"HELM: block app.exe (out)\""], runner.Commands);
    }

    [WindowsFact]
    public void A_failing_runner_reports_its_failure()
    {
        var runner = new RecordingRunner { Failure = "The administrator prompt was cancelled; the firewall was not changed." };
        var firewall = Firewall(runner, []);

        Assert.False(firewall.TryBlockProgram(App, FirewallDirection.Inbound, out var failure));

        Assert.Equal(runner.Failure, failure);
        Assert.Single(runner.Commands);
    }

    [WindowsFact]
    public void Reads_state_and_rules_from_the_registry_without_elevation()
    {
        var firewall = new WindowsFirewall(new RecordingRunner(), elevated: Environment.IsPrivilegedProcess);
        var stopwatch = Stopwatch.StartNew();
        var rules = firewall.GetRules();
        var first = stopwatch.Elapsed;
        rules = firewall.GetRules();
        var second = stopwatch.Elapsed - first;
        var info = firewall.GetInfo();

        var unresolved = rules.Count(r => r.Name.StartsWith('@'));
        output.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"{info.Name}: enabled {info.Enabled}, can modify {info.CanModify}, can list blocked {info.CanListBlocked}; " +
            $"notes: {string.Join(" | ", info.Notes)}"));
        output.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"{rules.Count} rules ({rules.Count(r => r.Action == FirewallAction.Block)} block, " +
            $"{rules.Count(r => r.Enabled)} enabled, {rules.Count(r => r.Program is not null)} with a program, " +
            $"{unresolved} names unresolved, {rules.Count(r => r.CreatedByHelm)} by HELM); first read " +
            $"{first.TotalMilliseconds:F1} ms (resolves names), second {second.TotalMilliseconds:F1} ms"));
        foreach (var rule in rules.Where(r => r.Action == FirewallAction.Block).Take(5))
        {
            output.WriteLine($"  {rule.Name} | {rule.Direction} | {rule.Program} | {rule.Protocol}");
        }

        Assert.Equal("Windows Defender Firewall", info.Name);
        Assert.NotNull(info.Enabled);
        Assert.True(rules.Count > 50);
        Assert.True(unresolved < rules.Count / 10, $"{unresolved} names unresolved");
        Assert.DoesNotContain(rules, r => r.Program?.Contains('%', StringComparison.Ordinal) == true);
        var states = WindowsFirewall.ReadProfileStates();
        Assert.Equal(3, states.Count);
        Assert.All(states, s => Assert.NotNull(s.Enabled));
        if (!Environment.IsPrivilegedProcess)
        {
            Assert.False(info.CanListBlocked);
            Assert.Contains(info.Notes, n => n.Contains("administrator", StringComparison.Ordinal));
            Assert.Empty(firewall.GetBlockedConnections(DateTimeOffset.Now.AddHours(-1)));
        }
    }

    [WindowsFact]
    public void Filtering_platform_events_report_whether_they_are_readable_here()
    {
        var readable = WfpNetEvents.CanRead(out var error);
        output.WriteLine($"elevated {Environment.IsPrivilegedProcess}: WFP net events readable {readable}, error {error} (0x{error:X8})");
        if (readable)
        {
            var blocked = new List<BlockedConnection>();
            Assert.True(WfpNetEvents.TryRead(DateTimeOffset.Now.AddHours(-1), blocked, out _));
            output.WriteLine($"{blocked.Count} blocked in the last hour");
            foreach (var b in blocked.Take(5))
            {
                output.WriteLine($"  {b.Time:T} {b.Direction} {b.Protocol} {b.Local} -> {b.Remote} {b.Program}");
            }
        }
    }

    [WindowsFact]
    public void Filtering_platform_layouts_match_the_sdk()
    {
        // MSVC against fwpmtypes.h of SDK 10.0.26100: FWPM_NET_EVENT2 120 bytes (header2 104, type at 104,
        // classifyDrop at 112), CLASSIFY_DROP2 56 bytes (msFwpDirection at 24), ENUM_TEMPLATE0 32 bytes.
        Assert.Equal(120, Marshal.SizeOf<FwpmNetEvent2>());
        Assert.Equal(8, Marshal.OffsetOf<FwpmNetEvent2>(nameof(FwpmNetEvent2.Flags)));
        Assert.Equal(12, Marshal.OffsetOf<FwpmNetEvent2>(nameof(FwpmNetEvent2.IpVersion)));
        Assert.Equal(16, Marshal.OffsetOf<FwpmNetEvent2>(nameof(FwpmNetEvent2.IpProtocol)));
        Assert.Equal(20, Marshal.OffsetOf<FwpmNetEvent2>(nameof(FwpmNetEvent2.LocalAddress)));
        Assert.Equal(36, Marshal.OffsetOf<FwpmNetEvent2>(nameof(FwpmNetEvent2.RemoteAddress)));
        Assert.Equal(52, Marshal.OffsetOf<FwpmNetEvent2>(nameof(FwpmNetEvent2.LocalPort)));
        Assert.Equal(54, Marshal.OffsetOf<FwpmNetEvent2>(nameof(FwpmNetEvent2.RemotePort)));
        Assert.Equal(64, Marshal.OffsetOf<FwpmNetEvent2>(nameof(FwpmNetEvent2.AppIdSize)));
        Assert.Equal(72, Marshal.OffsetOf<FwpmNetEvent2>(nameof(FwpmNetEvent2.AppIdData)));
        Assert.Equal(104, Marshal.OffsetOf<FwpmNetEvent2>(nameof(FwpmNetEvent2.Type)));
        Assert.Equal(112, Marshal.OffsetOf<FwpmNetEvent2>(nameof(FwpmNetEvent2.ClassifyDrop)));
        Assert.Equal(56, Marshal.SizeOf<FwpmNetEventClassifyDrop2>());
        Assert.Equal(24, Marshal.OffsetOf<FwpmNetEventClassifyDrop2>(nameof(FwpmNetEventClassifyDrop2.MsFwpDirection)));
        Assert.Equal(32, Marshal.SizeOf<FwpmNetEventEnumTemplate>());
        Assert.Equal(24, Marshal.OffsetOf<FwpmNetEventEnumTemplate>(nameof(FwpmNetEventEnumTemplate.FilterConditions)));
    }

    [WindowsFact]
    public unsafe void A_classify_drop_event_becomes_a_blocked_connection()
    {
        var drives = new WfpNetEvents.DriveMap([(@"\Device\HarddiskVolume3", "C:")]);
        var app = "\\device\\harddiskvolume3\\program files\\app\\app.exe\0";
        var drop = new FwpmNetEventClassifyDrop2 { MsFwpDirection = MsFwpDirectionIn };
        fixed (char* appId = app)
        {
            var e = new FwpmNetEvent2
            {
                TimeStamp = new DateTimeOffset(2026, 10, 11, 12, 0, 0, TimeSpan.Zero).ToFileTime(),
                Flags = FwpmNetEventFlagIpProtocolSet | FwpmNetEventFlagLocalAddrSet | FwpmNetEventFlagRemoteAddrSet |
                    FwpmNetEventFlagLocalPortSet | FwpmNetEventFlagRemotePortSet | FwpmNetEventFlagAppIdSet |
                    FwpmNetEventFlagIpVersionSet,
                IpVersion = FwpIpVersionV4,
                IpProtocol = 17,
                LocalPort = 5353,
                RemotePort = 40000,
                AppIdSize = (uint)(app.Length * 2),
                AppIdData = (byte*)appId,
                Type = FwpmNetEventTypeClassifyDrop,
                ClassifyDrop = &drop,
            };
            *(uint*)e.LocalAddress = 0xC0A8010A;  // 192.168.1.10 in host byte order
            *(uint*)e.RemoteAddress = 0x0A000001; // 10.0.0.1

            var blocked = WfpNetEvents.Convert(&e, drives);

            Assert.NotNull(blocked);
            Assert.Equal(new DateTimeOffset(2026, 10, 11, 12, 0, 0, TimeSpan.Zero), blocked.Time);
            Assert.Equal(FirewallDirection.Inbound, blocked.Direction);
            Assert.Equal(TransportProtocol.Udp, blocked.Protocol);
            Assert.Equal(IPEndPoint.Parse("192.168.1.10:5353"), blocked.Local);
            Assert.Equal(IPEndPoint.Parse("10.0.0.1:40000"), blocked.Remote);
            Assert.Equal(@"C:\program files\app\app.exe", blocked.Program);
            Assert.Equal(0, blocked.ProcessId);

            drop.MsFwpDirection = MsFwpDirectionOut;
            e.Flags &= ~FwpmNetEventFlagRemoteAddrSet;
            e.Type = 6; // classify allow: not a block
            Assert.Null(WfpNetEvents.Convert(&e, drives));
            e.Type = FwpmNetEventTypeClassifyDrop;
            var outbound = WfpNetEvents.Convert(&e, drives)!;
            Assert.Equal(FirewallDirection.Outbound, outbound.Direction);
            Assert.Null(outbound.Remote);
        }
    }

    [WindowsFact]
    public void The_drive_map_knows_the_system_drive()
    {
        var drives = WfpNetEvents.DriveMap.Create();
        var system = Path.GetPathRoot(Environment.SystemDirectory)!.TrimEnd('\\'); // "C:"
        var device = DeviceOf(system);
        output.WriteLine($"{system} = {device}");
        Assert.Equal(system + @"\Windows\x.exe", drives.ToDosPath(device + @"\Windows\x.exe"), ignoreCase: true);
        Assert.Equal(@"\device\unknown\x.exe", drives.ToDosPath(@"\device\unknown\x.exe"));
    }

    [WindowsFact]
    public void The_netsh_runner_reports_exit_codes_and_output_with_read_only_commands()
    {
        // Run as if elevated (directly, no UAC prompt) with commands that only read. The timeout is longer than the
        // product's minute: netsh has been seen to take over a minute to start on a busy shared desktop, and the
        // timeout itself is tested with a command that never finishes.
        var runner = new NetshRunner(elevated: true, Path.Combine(Environment.SystemDirectory, "netsh.exe"),
            TimeSpan.FromMinutes(3));

        Assert.True(runner.TryRun("advfirewall show currentprofile state", out var failure), failure);
        Assert.False(runner.TryRun("advfirewall firewall show rule name=\"HELM: no such rule 7f3a\"", out failure));

        output.WriteLine(failure);
        // Box-drawing characters would mean UTF-8 decoded with the OEM code page (seen before the fix on German Windows).
        Assert.DoesNotContain(failure!, c => c is >= '\u2500' and <= '\u257F');
        Assert.Contains("exit code", failure, StringComparison.Ordinal);
    }

    [WindowsFact]
    public async Task A_command_that_does_not_finish_in_time_is_killed_and_reported()
    {
        // cmd waits ~4 s (ping), then would write a marker file; the runner gives up after 1 s and kills the tree.
        var marker = Path.Combine(Path.GetTempPath(), $"helm-netsh-timeout-{Guid.NewGuid():N}.txt");
        var cmd = Path.Combine(Environment.SystemDirectory, "cmd.exe");
        var runner = new NetshRunner(elevated: true, cmd, TimeSpan.FromSeconds(1));
        var stopwatch = Stopwatch.StartNew();

        var run = OnOwnThread(() => (runner.TryRun($"/d /c ping -n 5 127.0.0.1 >nul & echo done>\"{marker}\"",
            out var failure), failure));
        var (succeeded, failure) = await run.WaitAsync(TimeSpan.FromSeconds(30)); // TimeoutException: never returned
        output.WriteLine($"returned after {stopwatch.Elapsed.TotalSeconds:F2} s: {failure}");

        Assert.False(succeeded);
        Assert.Contains("did not finish", failure, StringComparison.Ordinal);
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(4), $"took {stopwatch.Elapsed.TotalSeconds:F2} s");
        await Task.Delay(TimeSpan.FromSeconds(5));
        Assert.False(File.Exists(marker), "the command kept running after the timeout");
    }

    [WindowsFact]
    public async Task A_command_that_writes_a_lot_to_stderr_does_not_deadlock()
    {
        // About 50 KB on stderr before stdout closes: far more than the pipe buffer (4 KB) holds.
        var cmd = Path.Combine(Environment.SystemDirectory, "cmd.exe");
        var runner = new NetshRunner(elevated: true, cmd, TimeSpan.FromMinutes(4));

        var run = OnOwnThread(() => (runner.TryRun(
            "/d /c (for /L %i in (1,1,1000) do @echo 0123456789012345678901234567890123456789012345 1>&2) & exit /b 3",
            out var failure), failure));
        // A deadlock never ends; the guard is long because on a busy shared desktop starting a console process has
        // been seen to stall for over a minute (the same command takes about 0.2 s otherwise).
        var (succeeded, failure) = await run.WaitAsync(TimeSpan.FromMinutes(3)); // TimeoutException: deadlocked

        Assert.False(succeeded);
        Assert.StartsWith("netsh failed with exit code 3: 0123456789", failure, StringComparison.Ordinal);
    }

    [WindowsFact]
    public void Netsh_text_is_decoded_as_utf8_or_the_oem_code_page()
    {
        Assert.Equal("Kriterien \u00FCberein.", NetshRunner.Decode([.. "Kriterien "u8, 0xC3, 0xBC, .. "berein."u8]));
        // 0x81 is invalid UTF-8; in the OEM code page of a German or US system it is a u with umlaut.
        Assert.Equal(1, NetshRunner.Decode([0x81]).Length);
    }

    /// <summary>
    /// Runs <paramref name="work"/> on a thread of its own, so the guard around it does not depend on the thread pool
    /// (busy in a full parallel test run).
    /// </summary>
    private static Task<T> OnOwnThread<T>(Func<T> work)
    {
        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                completion.SetResult(work());
            }
            catch (Exception ex)
            {
                completion.SetException(ex);
            }
        })
        {
            IsBackground = true,
        };
        thread.Start();
        return completion.Task;
    }

    private static unsafe string DeviceOf(string drive)
    {
        var buffer = stackalloc char[1024];
        var length = QueryDosDevice(drive, buffer, 1024);
        var text = new ReadOnlySpan<char>(buffer, (int)length);
        return new string(text[..text.IndexOf('\0')]);
    }

    private static WindowsFirewall Firewall(RecordingRunner runner, IReadOnlyList<FirewallRule> rules) =>
        new(runner, elevated: false, fileExists: static path => path == App, readRules: () => rules);

    private static FirewallRule HelmRule(string name, string program) =>
        new(name, name, true, name.EndsWith("(in)", StringComparison.Ordinal) ? FirewallDirection.Inbound : FirewallDirection.Outbound,
            FirewallAction.Block, program, "Any", null, null, CreatedByHelm: true);

    private sealed class RecordingRunner : IFirewallCommandRunner
    {
        public List<string> Commands { get; } = [];

        public string? Failure { get; init; }

        public bool TryRun(string arguments, out string? failure)
        {
            Commands.Add(arguments);
            failure = Failure;
            return Failure is null;
        }
    }
}
