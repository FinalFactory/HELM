using System.Runtime.Versioning;
using System.Security;
using Helm.Core.SystemInfo;
using Microsoft.Win32;

namespace Helm.Platform.Windows.SystemInfo;

/// <summary>
/// Programs that start at login: the Run and RunOnce registry keys (current user, machine, and the machine's 32-bit
/// view under WOW6432Node) and the user and common Startup folders. The enabled state comes from Explorer's
/// StartupApproved keys, which Task Manager writes when an entry is disabled. Every file of a Startup folder is listed
/// (Explorer runs them all, scripts included). Shortcuts are listed by file name and not resolved (that needs COM);
/// their command is the shortcut's path.
/// </summary>
/// <remarks>Stateless and thread-safe. A location that cannot be read is skipped.</remarks>
[SupportedOSPlatform("windows")]
internal sealed class WindowsStartupItems : IStartupItems
{
    private const string CurrentVersion = @"Microsoft\Windows\CurrentVersion";
    private const string Approved = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\";

    public IReadOnlyList<StartupItem> GetStartupItems()
    {
        var items = new List<StartupItem>();

        AddRegistry(items, Registry.CurrentUser, "HKCU", @"Software\" + CurrentVersion + @"\Run", StartupScope.User,
            Approved + "Run");
        AddRegistry(items, Registry.CurrentUser, "HKCU", @"Software\" + CurrentVersion + @"\RunOnce",
            StartupScope.User, approvalKey: null);

        AddRegistry(items, Registry.LocalMachine, "HKLM", @"SOFTWARE\" + CurrentVersion + @"\Run",
            StartupScope.Machine, Approved + "Run");
        AddRegistry(items, Registry.LocalMachine, "HKLM", @"SOFTWARE\" + CurrentVersion + @"\RunOnce",
            StartupScope.Machine, approvalKey: null);

        // 32-bit programs register here; Explorer keeps their state under Run32.
        AddRegistry(items, Registry.LocalMachine, "HKLM", @"SOFTWARE\WOW6432Node\" + CurrentVersion + @"\Run",
            StartupScope.Machine, Approved + "Run32");
        AddRegistry(items, Registry.LocalMachine, "HKLM", @"SOFTWARE\WOW6432Node\" + CurrentVersion + @"\RunOnce",
            StartupScope.Machine, approvalKey: null);

        AddFolder(items, Environment.GetFolderPath(Environment.SpecialFolder.Startup), StartupScope.User,
            Registry.CurrentUser);
        AddFolder(items, Environment.GetFolderPath(Environment.SpecialFolder.CommonStartup), StartupScope.Machine,
            Registry.LocalMachine);
        return items;
    }

    /// <summary>
    /// A StartupApproved value: binary, the first byte holds the state. Task Manager writes 0x02 (or 0x06) for
    /// enabled and 0x03 for disabled; an odd first byte means disabled. A missing or malformed value means enabled,
    /// as Explorer treats it.
    /// </summary>
    internal static bool IsEnabled(object? approval) =>
        approval is not byte[] { Length: > 0 } bytes || (bytes[0] & 0x01) == 0;

    /// <summary>
    /// The command as Windows runs it: a REG_SZ value ends at its first null character, even when the stored data
    /// carries bytes after it (some installers write their whole buffer).
    /// </summary>
    internal static string CleanCommand(string value)
    {
        var end = value.IndexOf('\0', StringComparison.Ordinal);
        return end < 0 ? value : value[..end];
    }

    /// <summary>
    /// Explorer shell-executes every file of a Startup folder at login (programs, shortcuts, scripts such as
    /// <c>.vbs</c>/<c>.js</c>/<c>.wsf</c>/<c>.ps1</c>, <c>.url</c>, <c>.appref-ms</c>, even documents), hidden ones
    /// included; only the folder's own <c>desktop.ini</c> is skipped. So everything else is listed: a startup list
    /// that hid scripts would hide the most common persistence trick.
    /// </summary>
    internal static bool IsStartupFile(string fileName) =>
        !string.Equals(fileName, "desktop.ini", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The files of a Startup folder that run at login. Subfolders are not entered: Explorer does not run their
    /// contents (Autoruns parks disabled entries in <c>AutorunsDisabled</c>).
    /// </summary>
    internal static IEnumerable<string> EnumerateStartupFiles(string folder)
    {
        // AttributesToSkip defaults to Hidden | System; Explorer launches hidden files, so nothing is skipped here.
        var options = new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = true };
        foreach (var path in Directory.EnumerateFiles(folder, "*", options))
        {
            if (IsStartupFile(Path.GetFileName(path)))
            {
                yield return path;
            }
        }
    }

    private static void AddRegistry(List<StartupItem> items, RegistryKey hive, string hiveName, string path,
        StartupScope scope, string? approvalKey)
    {
        try
        {
            using var key = hive.OpenSubKey(path);
            if (key is null)
            {
                return;
            }

            using var approval = approvalKey is null ? null : hive.OpenSubKey(approvalKey);
            var location = hiveName + @"\" + path;
            foreach (var name in key.GetValueNames())
            {
                // The unnamed default value is not an entry; non-string values are not commands.
                if (name.Length == 0 || key.GetValue(name) is not string value)
                {
                    continue;
                }

                var command = CleanCommand(value);

                var enabled = IsEnabled(approval?.GetValue(name));
                items.Add(new StartupItem(name, command, location, scope, enabled));
            }
        }
        catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or IOException)
        {
            // Not readable for this user: the location is left out.
        }
    }

    private static void AddFolder(List<StartupItem> items, string folder, StartupScope scope, RegistryKey hive)
    {
        if (folder.Length == 0 || !Directory.Exists(folder))
        {
            return;
        }

        try
        {
            using var approval = hive.OpenSubKey(Approved + "StartupFolder");
            foreach (var path in EnumerateStartupFiles(folder))
            {
                var fileName = Path.GetFileName(path);
                var enabled = IsEnabled(approval?.GetValue(fileName));
                items.Add(new StartupItem(Path.GetFileNameWithoutExtension(fileName), path, folder, scope, enabled));
            }
        }
        catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or IOException)
        {
            // Not readable for this user: the folder is left out.
        }
    }
}
