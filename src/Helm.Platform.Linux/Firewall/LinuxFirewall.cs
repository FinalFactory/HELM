using System.Text.Json;
using Helm.Core.Network;
using Helm.Platform.Linux.SystemInfo;

namespace Helm.Platform.Linux.Firewall;

/// <summary>Which firewall front-ends are installed.</summary>
[Flags]
internal enum FirewallTools
{
    None = 0,
    Nft = 1,
    Ufw = 2,
    Firewalld = 4,
}

/// <summary>
/// The Linux firewall as HELM sees it: ufw, firewalld or plain nftables, whichever is installed (in that order of
/// preference: the front-end the user manages it with). Read-only.
/// </summary>
/// <remarks>
/// <para>
/// <b>Reading.</b> Whether ufw is enabled comes from <c>/etc/ufw/ufw.conf</c> (world-readable); firewalld's state
/// from <c>systemctl is-active</c>; plain nftables' from the ruleset as root (enabled only when something is dropped
/// or rejected for this machine's traffic, see <see cref="NftRulesetParser.Filters"/>), otherwise from
/// <c>systemctl is-active nftables</c>. The rules need root (<c>CAP_NET_ADMIN</c>): <c>ufw status
/// numbered</c> when ufw is active, otherwise <c>nft -j list ruleset</c> (also what firewalld programs). Without root
/// the rule list is empty and <see cref="FirewallInfo.Notes"/> says why.
/// </para>
/// <para>
/// <b>Blocking a program</b> is not offered: nftables, iptables, ufw and firewalld match addresses, ports, users
/// (<c>meta skuid</c>) and cgroups, never an executable. <b>Blocked connections</b> are not listed: the kernel only
/// reports them through a logging rule into the kernel log, which needs root and a rule HELM does not add.
/// </para>
/// Commands run through an <see cref="ICommandRunner"/> with fixed arguments and absolute executable paths (no shell,
/// no PATH search); nothing from the caller reaches a command line. On demand only; thread-safe (no shared state).
/// </remarks>
internal sealed class LinuxFirewall : IFirewall
{
    public const string NotPerProgram = "Linux firewalls (nftables, iptables, ufw, firewalld) filter by address, " +
        "port, user or cgroup, not by program, so HELM cannot block a single application here. Block its ports or " +
        "remote addresses in your firewall tool instead.";

    public const string NoBlockedList = "Blocked connections are not listed on Linux: the firewall only reports " +
        "them through a logging rule into the kernel log, which needs root and a rule HELM does not add.";

    public const string NeedsRoot = "Reading the firewall rules needs root (CAP_NET_ADMIN); HELM is running as an " +
        "ordinary user, so the rules are not shown.";

    private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(10);
    private static readonly string[] ExecutableDirectories = ["/usr/sbin", "/sbin", "/usr/bin", "/bin"];

    private readonly ICommandRunner _runner;
    private readonly string _etcRoot;
    private readonly bool _isRoot;
    private readonly string? _nft;
    private readonly string? _ufw;
    private readonly string? _firewallCmd;
    private readonly string? _systemctl;

    internal LinuxFirewall(ICommandRunner runner, string etcRoot, bool isRoot, Func<string, bool> fileExists)
    {
        ArgumentNullException.ThrowIfNull(runner);
        ArgumentNullException.ThrowIfNull(etcRoot);
        ArgumentNullException.ThrowIfNull(fileExists);
        _runner = runner;
        _etcRoot = etcRoot;
        _isRoot = isRoot;
        _nft = Find("nft", fileExists);
        _ufw = Find("ufw", fileExists);
        _firewallCmd = Find("firewalld", fileExists) ?? Find("firewall-cmd", fileExists);
        _systemctl = Systemctl.Find(fileExists);
    }

    public FirewallTools Tools =>
        (_nft is null ? FirewallTools.None : FirewallTools.Nft) |
        (_ufw is null ? FirewallTools.None : FirewallTools.Ufw) |
        (_firewallCmd is null ? FirewallTools.None : FirewallTools.Firewalld);

    /// <summary>The firewall of this machine, or null when none of nft, ufw and firewalld is installed.</summary>
    public static LinuxFirewall? TryCreate(LinuxPlatformOptions options, ICommandRunner runner, bool isRoot,
        Func<string, bool>? fileExists = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        var firewall = new LinuxFirewall(runner, options.EtcRoot, isRoot, fileExists ?? File.Exists);
        return firewall.Tools == FirewallTools.None ? null : firewall;
    }

    public FirewallInfo GetInfo()
    {
        var notes = new List<string>();
        string name;
        bool? enabled;
        if (_ufw is not null)
        {
            name = "ufw";
            enabled = ReadUfwEnabled();
            if (_isRoot && Run(_ufw, ["status", "verbose"]) is { Succeeded: true } verbose)
            {
                enabled = UfwOutputParser.ParseActive(verbose.Output) ?? enabled;
                if (UfwOutputParser.ParseDefaults(verbose.Output) is { } defaults)
                {
                    notes.Add(defaults);
                }
            }
        }
        else if (_firewallCmd is not null)
        {
            name = "firewalld";
            enabled = IsServiceActive("firewalld");
        }
        else
        {
            name = "nftables";
            enabled = _isRoot ? FiltersTraffic() : null;
            enabled ??= IsServiceActive("nftables") is true ? true : null;
        }

        if (!_isRoot)
        {
            notes.Add(NeedsRoot);
        }
        else if (_ufw is null && _nft is null)
        {
            notes.Add("nft is not installed, so the rules firewalld manages cannot be listed.");
        }

        notes.Add(NotPerProgram);
        notes.Add(NoBlockedList);
        return new FirewallInfo(name, enabled, CanModify: false, CanListBlocked: false, notes);
    }

    public IReadOnlyList<FirewallRule> GetRules()
    {
        if (!_isRoot)
        {
            return [];
        }

        if (_ufw is not null && ReadUfwEnabled() is not false && Run(_ufw, ["status", "numbered"]) is
                { Succeeded: true } numbered && UfwOutputParser.ParseActive(numbered.Output) is true)
        {
            return UfwOutputParser.ParseNumbered(numbered.Output);
        }

        if (_nft is not null && Run(_nft, ["-j", "list", "ruleset"]) is { Succeeded: true } ruleset)
        {
            try
            {
                return NftRulesetParser.Parse(ruleset.Output);
            }
            catch (JsonException)
            {
                return [];
            }
        }

        return [];
    }

    public IReadOnlyList<BlockedConnection> GetBlockedConnections(DateTimeOffset since) => [];

    public bool TryBlockProgram(string program, FirewallDirection direction, out string? failure)
    {
        ArgumentNullException.ThrowIfNull(program);
        failure = NotPerProgram;
        return false;
    }

    public bool TryRemoveRule(string id, out string? failure)
    {
        ArgumentNullException.ThrowIfNull(id);
        failure = "HELM does not create firewall rules on Linux, so it has none to remove. Manage the rules with " +
            "your firewall tool (ufw, firewall-cmd or nft).";
        return false;
    }

    /// <summary><c>ENABLED=yes|no</c> in <c>/etc/ufw/ufw.conf</c>, or null when unreadable.</summary>
    private bool? ReadUfwEnabled()
    {
        try
        {
            foreach (var line in File.ReadLines(Path.Combine(_etcRoot, "ufw", "ufw.conf")))
            {
                var trimmed = line.Trim();
                if (trimmed.StartsWith("ENABLED=", StringComparison.Ordinal))
                {
                    return trimmed["ENABLED=".Length..].Trim('"', '\'', ' ') switch
                    {
                        "yes" => true,
                        "no" => false,
                        _ => null,
                    };
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Unknown.
        }

        return null;
    }

    private bool? IsServiceActive(string unit)
    {
        if (_systemctl is null)
        {
            return null;
        }

        var result = new Systemctl(_runner, _systemctl).Run(CommandTimeout, ["--no-pager"], "is-active", [unit]);
        return result.Output.Trim() switch
        {
            "active" => true,
            "inactive" or "failed" => false,
            _ => null,
        };
    }

    /// <summary>
    /// Whether the ruleset filters this machine's traffic (root only): see <see cref="NftRulesetParser.Filters"/>.
    /// Null when nft cannot be run or its output is not JSON.
    /// </summary>
    private bool? FiltersTraffic()
    {
        if (_nft is null || Run(_nft, ["-j", "list", "ruleset"]) is not { Succeeded: true } ruleset)
        {
            return null;
        }

        try
        {
            return NftRulesetParser.Filters(ruleset.Output);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private CommandResult Run(string executable, string[] arguments) => _runner.Run(executable, arguments,
        CommandTimeout);

    private static string? Find(string name, Func<string, bool> fileExists)
    {
        foreach (var directory in ExecutableDirectories)
        {
            var path = directory + "/" + name;
            if (fileExists(path))
            {
                return path;
            }
        }

        return null;
    }
}
