using System.Runtime.Versioning;
using Helm.Core.SystemInfo;
using Helm.Platform.Windows.SystemInfo;
using Microsoft.Win32;
using Xunit.Abstractions;

namespace Helm.Platform.Windows.Tests.SystemInfo;

[SupportedOSPlatform("windows")]
public class WindowsStartupItemsTests(ITestOutputHelper output)
{
    [WindowsFact]
    public void Lists_the_run_keys_and_startup_folders()
    {
        var items = new WindowsStartupItems().GetStartupItems();
        foreach (var item in items)
        {
            output.WriteLine($"{item.Scope} {(item.Enabled ? "on " : "off")} {item.Name} | {item.Location} | {item.Command}");
        }

        // A machine may have no startup entries at all; then the result is a clear empty list.
        Assert.NotNull(items);
        Assert.All(items, item =>
        {
            Assert.False(string.IsNullOrWhiteSpace(item.Name));
            Assert.False(string.IsNullOrWhiteSpace(item.Location));
            Assert.NotNull(item.Command);
            if (item.Location.StartsWith("HKCU", StringComparison.Ordinal))
            {
                Assert.Equal(StartupScope.User, item.Scope);
            }
            else if (item.Location.StartsWith("HKLM", StringComparison.Ordinal))
            {
                Assert.Equal(StartupScope.Machine, item.Scope);
            }
        });

        // Every value of the user's Run key appears, with its own command.
        using var run = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run");
        foreach (var name in run?.GetValueNames() ?? [])
        {
            if (name.Length > 0 && run!.GetValue(name) is string command)
            {
                Assert.Contains(items, i => i.Name == name && i.Command == command
                    && i.Location == @"HKCU\Software\Microsoft\Windows\CurrentVersion\Run");
            }
        }

        var userFolder = Environment.GetFolderPath(Environment.SpecialFolder.Startup);
        if (Directory.Exists(userFolder))
        {
            foreach (var file in Directory.EnumerateFiles(userFolder, "*.lnk"))
            {
                Assert.Contains(items, i => i.Command == file && i.Location == userFolder
                    && i.Name == Path.GetFileNameWithoutExtension(file) && i.Scope == StartupScope.User);
            }

            Assert.DoesNotContain(items, i => i.Name.Equals("desktop", StringComparison.OrdinalIgnoreCase)
                && i.Location == userFolder);
        }
    }

    [Theory]
    [InlineData(new byte[] { 0x02, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 }, true)]
    [InlineData(new byte[] { 0x06, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 }, true)]
    [InlineData(new byte[] { 0x03, 0, 0, 0, 0x6E, 0x2A, 0x1B, 0x22, 0x5C, 0x3E, 0xDB, 0x01 }, false)]
    [InlineData(new byte[] { 0x01 }, false)]
    [InlineData(new byte[] { }, true)]
    public void Startup_approved_bytes_decide_the_state(byte[] value, bool enabled) =>
        Assert.Equal(enabled, WindowsStartupItems.IsEnabled(value));

    [Theory]
    [InlineData("\"C:\\Tools\\usb3Monitor.exe\"\0\u2020R@`\u0160B", "\"C:\\Tools\\usb3Monitor.exe\"")]
    [InlineData("C:\\Tools\\a.exe --flag", "C:\\Tools\\a.exe --flag")]
    [InlineData("\0", "")]
    public void Commands_end_at_the_first_null_character(string stored, string expected) =>
        Assert.Equal(expected, WindowsStartupItems.CleanCommand(stored));

    [WindowsFact]
    public void Listed_commands_contain_no_null_characters() =>
        Assert.All(new WindowsStartupItems().GetStartupItems(), i => Assert.DoesNotContain('\0', i.Command));

    [Fact]
    public void Missing_or_non_binary_approval_means_enabled()
    {
        Assert.True(WindowsStartupItems.IsEnabled(null));
        Assert.True(WindowsStartupItems.IsEnabled("03"));
        Assert.True(WindowsStartupItems.IsEnabled(3));
    }

    [Theory]
    [InlineData("ShareX.lnk", true)]
    [InlineData("tool.EXE", true)]
    [InlineData("script.cmd", true)]
    [InlineData("script.bat", true)]
    // Regression: Explorer shell-executes every file in a Startup folder at login, so scripts, URLs, ClickOnce
    // references and even documents run and must be listed (a common persistence vector).
    [InlineData("update.vbs", true)]
    [InlineData("payload.js", true)]
    [InlineData("job.wsf", true)]
    [InlineData("site.url", true)]
    [InlineData("App.appref-ms", true)]
    [InlineData("readme.txt", true)]
    [InlineData("no-extension", true)]
    [InlineData("desktop.ini", false)]
    [InlineData("Desktop.INI", false)]
    public void Startup_folder_lists_every_file_except_desktop_ini(string fileName, bool listed) =>
        Assert.Equal(listed, WindowsStartupItems.IsStartupFile(fileName));

    [WindowsFact]
    public void Startup_folder_enumeration_skips_subfolders_and_desktop_ini_but_keeps_hidden_files()
    {
        var folder = Directory.CreateTempSubdirectory("helm-startup-").FullName;
        try
        {
            File.WriteAllText(Path.Combine(folder, "update.vbs"), "");
            File.WriteAllText(Path.Combine(folder, "tool.lnk"), "");
            var desktopIni = Path.Combine(folder, "desktop.ini");
            File.WriteAllText(desktopIni, "");
            File.SetAttributes(desktopIni, FileAttributes.Hidden | FileAttributes.System);
            // Explorer launches hidden files too (droppers hide themselves), so they are listed.
            var hidden = Path.Combine(folder, "hidden.cmd");
            File.WriteAllText(hidden, "");
            File.SetAttributes(hidden, FileAttributes.Hidden);
            // Autoruns moves disabled entries into this subfolder; Explorer does not run its contents.
            Directory.CreateDirectory(Path.Combine(folder, "AutorunsDisabled"));
            File.WriteAllText(Path.Combine(folder, "AutorunsDisabled", "old.lnk"), "");

            var listed = WindowsStartupItems.EnumerateStartupFiles(folder).Select(Path.GetFileName).Order();

            Assert.Equal(["hidden.cmd", "tool.lnk", "update.vbs"], listed);
        }
        finally
        {
            foreach (var file in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories))
            {
                File.SetAttributes(file, FileAttributes.Normal);
            }

            Directory.Delete(folder, recursive: true);
        }
    }
}
