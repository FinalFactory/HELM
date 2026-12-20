namespace Helm.Core;

/// <summary>
/// Creates HELM's state files (history, process history, incidents, log) so only their owner can read them on Linux
/// and macOS: directories 0700, files 0600. They hold every application's paths and usage over time. On Windows the
/// per-user state folder below <c>%LOCALAPPDATA%</c> already grants only the user (and SYSTEM, Administrators), and
/// the system folder gets its ACL from the collector; these helpers then create normally.
/// </summary>
public static class PrivateFiles
{
    private const UnixFileMode OwnerDirectory = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    private const UnixFileMode OwnerFile = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    /// <summary>Creates <paramref name="path"/> (and missing parents) owner-only; an existing directory is left as it is.</summary>
    public static void CreateDirectory(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(path);
        }
        else
        {
            Directory.CreateDirectory(path, OwnerDirectory);
        }
    }

    /// <summary>
    /// Creates <paramref name="path"/> owner-only, and makes it owner-only when it exists already. Only for HELM's own
    /// default folders: a folder the user chose keeps its mode.
    /// </summary>
    public static void EnsurePrivateDirectory(string path)
    {
        CreateDirectory(path);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, OwnerDirectory);
        }
    }

    /// <summary>Options for a <see cref="FileStream"/> that creates its file owner-only (0600) on Linux and macOS.</summary>
    public static FileStreamOptions Options(FileMode mode, FileAccess access, FileShare share, int bufferSize = 4096)
    {
        var options = new FileStreamOptions { Mode = mode, Access = access, Share = share, BufferSize = bufferSize };
        if (!OperatingSystem.IsWindows() && mode != FileMode.Open && mode != FileMode.Truncate)
        {
            options.UnixCreateMode = OwnerFile;
        }

        return options;
    }
}
