using System.ComponentModel;
using Helm.Core.Network;
using Helm.Runtime;

namespace Helm.App.ViewModels.Network;

/// <summary>
/// Firewall changes from the UI (Network activity, the process details drawer). They may show an elevation prompt and
/// wait for the user, so the async forms run on the thread pool; the synchronous forms are for code that already runs
/// in the background. A refusal, or an error talking to the collector, comes back as the failure text; nothing throws
/// for an expected failure.
/// </summary>
public static class FirewallActions
{
    /// <summary>Adds a HELM rule that blocks <paramref name="program"/> (off the UI thread).</summary>
    public static Task<(bool Ok, string? Failure)> BlockProgramAsync(IHelmSession session, string program,
        FirewallDirection direction)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentException.ThrowIfNullOrWhiteSpace(program);
        return Task.Run(() => BlockProgram(session, program, direction));
    }

    /// <summary>Removes a rule HELM created (off the UI thread).</summary>
    public static Task<(bool Ok, string? Failure)> RemoveRuleAsync(IHelmSession session, string id)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        return Task.Run(() => RemoveRule(session, id));
    }

    /// <summary>Blocks a program on the calling thread (may wait for an elevation prompt).</summary>
    public static (bool Ok, string? Failure) BlockProgram(IHelmSession session, string program,
        FirewallDirection direction)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentException.ThrowIfNullOrWhiteSpace(program);
        return Run(() => (session.TryBlockProgram(program, direction, out var failure), failure),
            "The firewall did not add the rule.");
    }

    /// <summary>Removes a HELM rule on the calling thread (may wait for an elevation prompt).</summary>
    public static (bool Ok, string? Failure) RemoveRule(IHelmSession session, string id)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        return Run(() => (session.TryRemoveFirewallRule(id, out var failure), failure),
            "The firewall did not remove the rule.");
    }

    private static (bool Ok, string? Failure) Run(Func<(bool Ok, string? Failure)> action, string fallback)
    {
        try
        {
            var (ok, failure) = action();
            return ok ? (true, null) : (false, string.IsNullOrWhiteSpace(failure) ? fallback : failure);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException
            or Win32Exception or TimeoutException or ObjectDisposedException)
        {
            // A lost collector connection or an OS error: the message is the failure.
            return (false, ex.Message);
        }
    }
}
