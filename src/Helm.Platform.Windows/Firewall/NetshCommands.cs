using System.Globalization;
using Helm.Core.Network;

namespace Helm.Platform.Windows.Firewall;

/// <summary>
/// Builds the <c>netsh advfirewall firewall</c> arguments for HELM's rules. Everything that ends up inside quotes
/// is validated first, so the command line can only ever say what HELM means (no quote, no variable, no control
/// character can reach netsh). Pure functions, testable on any OS.
/// </summary>
internal static class NetshCommands
{
    /// <summary>Longest program path HELM passes on (netsh and the firewall store take long paths; this is a sanity bound).</summary>
    public const int MaxPathLength = 2048;

    public const int MaxNameLength = 1024;

    /// <summary>The rule name for blocking <paramref name="program"/>: <c>HELM: block app.exe (out)</c>.</summary>
    public static string RuleName(string program, FirewallDirection direction, int ordinal = 1)
    {
        var name = string.Create(CultureInfo.InvariantCulture,
            $"{FirewallRuleText.HelmPrefix}block {Path.GetFileName(program)} ({DirectionText(direction)})");
        return ordinal <= 1 ? name : string.Create(CultureInfo.InvariantCulture, $"{name} {ordinal}");
    }

    /// <summary>
    /// Checks a program path for a block rule and returns it normalized: absolute, an existing file, and free of
    /// characters that could break out of the quotes (<c>"</c>), be expanded by the firewall (<c>%</c>) or end the
    /// command line (control characters).
    /// </summary>
    /// <param name="fileExists">Overridable for tests; defaults to <see cref="File.Exists(string?)"/>.</param>
    public static bool TryValidateProgram(string? program, out string normalized, out string? failure,
        Func<string, bool>? fileExists = null)
    {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(program))
        {
            failure = "No program path given.";
            return false;
        }

        if (program.Length > MaxPathLength)
        {
            failure = "The program path is too long.";
            return false;
        }

        if (ContainsUnsafe(program) || program.AsSpan().IndexOfAny(Path.GetInvalidPathChars()) >= 0)
        {
            failure = "The program path contains characters a firewall rule cannot take (quotes, %, control characters).";
            return false;
        }

        if (!Path.IsPathFullyQualified(program))
        {
            failure = "The program path must be absolute (for example C:\\Program Files\\App\\app.exe).";
            return false;
        }

        string full;
        try
        {
            full = Path.GetFullPath(program);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            failure = "The program path is not valid: " + ex.Message;
            return false;
        }

        if (!(fileExists ?? File.Exists)(full))
        {
            failure = $"The program '{full}' does not exist.";
            return false;
        }

        normalized = full;
        failure = null;
        return true;
    }

    /// <summary>Arguments that add an enabled block rule for a validated program.</summary>
    public static string AddBlockRule(string name, string validatedProgram, FirewallDirection direction)
    {
        if (!IsSafeName(name))
        {
            throw new ArgumentException("Unsafe rule name.", nameof(name));
        }

        if (ContainsUnsafe(validatedProgram))
        {
            throw new ArgumentException("Unsafe program path.", nameof(validatedProgram));
        }

        return string.Create(CultureInfo.InvariantCulture,
            $"advfirewall firewall add rule name=\"{name}\" dir={DirectionText(direction)} action=block program=\"{validatedProgram}\" enable=yes");
    }

    /// <summary>Arguments that enable every rule with this name.</summary>
    public static string EnableRule(string name)
    {
        if (!IsSafeName(name))
        {
            throw new ArgumentException("Unsafe rule name.", nameof(name));
        }

        return $"advfirewall firewall set rule name=\"{name}\" new enable=yes";
    }

    /// <summary>Arguments that delete every rule with this name.</summary>
    public static string DeleteRule(string name)
    {
        if (!IsSafeName(name))
        {
            throw new ArgumentException("Unsafe rule name.", nameof(name));
        }

        return $"advfirewall firewall delete rule name=\"{name}\"";
    }

    /// <summary>Whether <paramref name="name"/> is a HELM rule name that can go inside quotes.</summary>
    public static bool IsSafeName(string? name) =>
        name is { Length: > 0 and <= MaxNameLength } &&
        name.StartsWith(FirewallRuleText.HelmPrefix, StringComparison.Ordinal) && !ContainsUnsafe(name);

    private static string DirectionText(FirewallDirection direction) =>
        direction == FirewallDirection.Inbound ? "in" : "out";

    private static bool ContainsUnsafe(string text)
    {
        foreach (var c in text)
        {
            if (c is '"' or '%' || char.IsControl(c))
            {
                return true;
            }
        }

        return false;
    }
}
