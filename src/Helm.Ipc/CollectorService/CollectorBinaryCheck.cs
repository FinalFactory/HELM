using System.Security.Cryptography;
using System.Text;

namespace Helm.Ipc.CollectorService;

/// <summary>Pure helpers for comparing installed vs bundled collector binaries and parsing command lines.</summary>
public static class CollectorBinaryCheck
{
    /// <summary>
    /// True when both files exist and have identical SHA-256 hashes; false if either is missing, unreadable, or differs.
    /// </summary>
    public static bool AreSameBinary(string? pathA, string? pathB)
    {
        if (string.IsNullOrWhiteSpace(pathA) || string.IsNullOrWhiteSpace(pathB))
        {
            return false;
        }

        if (!File.Exists(pathA) || !File.Exists(pathB))
        {
            return false;
        }

        try
        {
            var infoA = new FileInfo(pathA);
            var infoB = new FileInfo(pathB);
            if (infoA.Length != infoB.Length)
            {
                return false;
            }

            Span<byte> hashA = stackalloc byte[32];
            Span<byte> hashB = stackalloc byte[32];
            using (var streamA = new FileStream(pathA, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                SHA256.HashData(streamA, hashA);
            }

            using (var streamB = new FileStream(pathB, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                SHA256.HashData(streamB, hashB);
            }

            return hashA.SequenceEqual(hashB);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// Extracts the executable path from a service or Run-key command line
    /// (<c>"C:\Program Files\HELM\helm-collector.exe" --run-mode always-on</c> or an unquoted path).
    /// </summary>
    public static string? TryExtractExecutablePath(string? commandLine)
    {
        if (string.IsNullOrWhiteSpace(commandLine))
        {
            return null;
        }

        var span = commandLine.AsSpan().Trim();
        if (span.IsEmpty)
        {
            return null;
        }

        if (span[0] == '"')
        {
            var end = span[1..].IndexOf('"');
            return end > 0 ? span.Slice(1, end).ToString() : null;
        }

        var space = span.IndexOf(' ');
        return space > 0 ? span[..space].ToString() : span.ToString();
    }

    /// <summary>True when a service command line contains the <c>--accept-changes</c> flag.</summary>
    public static bool HasAcceptChangesFlag(string? commandLine) =>
        commandLine is not null &&
        commandLine.Contains("--accept-changes", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Quotes one argument for a Windows command line (used with <c>ProcessStartInfo.UseShellExecute = true</c>, where
    /// <c>ArgumentList</c> cannot be used). Follows the standard Windows <c>CommandLineToArgvW</c> escaping rules.
    /// </summary>
    public static string QuoteWindowsArgument(string argument)
    {
        ArgumentNullException.ThrowIfNull(argument);
        if (argument.Length > 0 && !argument.AsSpan().ContainsAny(' ', '\t', '"'))
        {
            return argument;
        }

        var sb = new StringBuilder(argument.Length + 4);
        sb.Append('"');
        var backslashes = 0;
        foreach (var c in argument)
        {
            if (c == '\\')
            {
                backslashes++;
            }
            else if (c == '"')
            {
                sb.Append('\\', backslashes * 2 + 1);
                sb.Append('"');
                backslashes = 0;
            }
            else
            {
                if (backslashes > 0)
                {
                    sb.Append('\\', backslashes);
                    backslashes = 0;
                }

                sb.Append(c);
            }
        }

        if (backslashes > 0)
        {
            sb.Append('\\', backslashes * 2);
        }

        sb.Append('"');
        return sb.ToString();
    }
}
