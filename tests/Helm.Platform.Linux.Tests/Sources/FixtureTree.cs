namespace Helm.Platform.Linux.Tests.Sources;

/// <summary>
/// A procfs/sysfs/etc tree in a temporary directory: either a copy of a captured fixture (so a test can change
/// files without touching the shared copy) or built from scratch for small hand-made edge cases.
/// </summary>
internal sealed class FixtureTree : IDisposable
{
    private FixtureTree(string root)
    {
        Root = root;
        Directory.CreateDirectory(Path.Combine(root, "proc"));
        Directory.CreateDirectory(Path.Combine(root, "sys"));
        Directory.CreateDirectory(Path.Combine(root, "etc"));
        Options = new LinuxPlatformOptions
        {
            ProcRoot = Path.Combine(root, "proc"),
            SysRoot = Path.Combine(root, "sys"),
            EtcRoot = Path.Combine(root, "etc"),
            UsrLibRoot = Path.Combine(root, "usr", "lib"),
            RunRoot = Path.Combine(root, "run"),
            HomeDirectory = Path.Combine(root, "home"),
        };
    }

    public string Root { get; }

    public LinuxPlatformOptions Options { get; }

    /// <summary>Options pointing at a captured fixture in place (read-only use).</summary>
    public static LinuxPlatformOptions Captured(string name)
    {
        var root = CapturedRoot(name);
        return new LinuxPlatformOptions
        {
            ProcRoot = Path.Combine(root, "proc"),
            SysRoot = Path.Combine(root, "sys"),
            EtcRoot = Path.Combine(root, "etc"),
            UsrLibRoot = Path.Combine(root, "usr", "lib"),
            RunRoot = Path.Combine(root, "run"),
            HomeDirectory = Path.Combine(root, "home"),
        };
    }

    public static FixtureTree Empty() =>
        new(Path.Combine(Path.GetTempPath(), "helm-linux-sources-" + Guid.NewGuid().ToString("N")));

    /// <summary>A writable copy of a captured fixture.</summary>
    public static FixtureTree CopyOf(string name)
    {
        var tree = Empty();
        var source = CapturedRoot(name);
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(tree.Root, Path.GetRelativePath(source, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target);
        }

        return tree;
    }

    /// <summary>Writes (or replaces) a file; <paramref name="relativePath"/> uses '/' like the real paths.</summary>
    public FixtureTree Write(string relativePath, string content)
    {
        var path = PathOf(relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content.ReplaceLineEndings("\n"));
        return this;
    }

    public FixtureTree CreateDirectory(string relativePath)
    {
        Directory.CreateDirectory(PathOf(relativePath));
        return this;
    }

    public void Delete(string relativePath) => File.Delete(PathOf(relativePath));

    public string PathOf(string relativePath) =>
        Path.Combine(Root, relativePath.Replace('/', Path.DirectorySeparatorChar));

    public void Dispose()
    {
        try
        {
            Directory.Delete(Root, recursive: true);
        }
        catch (IOException)
        {
            // Best effort: a leftover temp directory must not fail a test.
        }
    }

    private static string CapturedRoot(string name) =>
        Path.Combine(AppContext.BaseDirectory, "Fixtures", "sources", name);
}
