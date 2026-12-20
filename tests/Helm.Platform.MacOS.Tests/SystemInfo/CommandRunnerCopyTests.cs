namespace Helm.Platform.MacOS.Tests.SystemInfo;

/// <summary>
/// The external-command runner exists twice (Linux and macOS have no shared assembly below Helm.Core). The copies
/// must stay identical apart from their namespace line, so a fix in one cannot be forgotten in the other.
/// </summary>
public sealed class CommandRunnerCopyTests
{
    [Fact]
    public void Linux_and_macos_command_runners_differ_only_in_the_namespace()
    {
        var root = FindRepositoryRoot();
        if (root is null)
        {
            // Run from a copied test output without the sources: nothing to compare.
            return;
        }

        var linux = Read(Path.Combine(root, "src", "Helm.Platform.Linux", "SystemInfo", "CommandRunner.cs"));
        var mac = Read(Path.Combine(root, "src", "Helm.Platform.MacOS", "SystemInfo", "CommandRunner.cs"));

        Assert.Equal(
            linux.Replace("namespace Helm.Platform.Linux.SystemInfo;", "namespace Helm.Platform.MacOS.SystemInfo;",
                StringComparison.Ordinal),
            mac);
    }

    private static string Read(string path) => File.ReadAllText(path).ReplaceLineEndings("\n");

    private static string? FindRepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null;
             directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "HELM.slnx")))
            {
                return directory.FullName;
            }
        }

        return null;
    }
}
