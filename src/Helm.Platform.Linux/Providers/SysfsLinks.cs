using System.Globalization;
using Helm.Core.Sensors;

namespace Helm.Platform.Linux.Providers;

/// <summary>
/// Maps a sysfs <c>device</c> symlink (for example <c>/sys/class/hwmon/hwmon3/device</c>) to the canonical
/// path of the device it points at (<c>/sys/devices/pci0000:00/0000:00:01.1/0000:03:00.0</c>), or null when
/// there is no such link. Providers take this as a seam so mapping logic is testable without symlinks.
/// </summary>
internal delegate string? DeviceLinkResolver(string linkPath);

/// <summary>Symlink and device-name helpers for sysfs. Discovery only; these allocate.</summary>
internal static class SysfsLinks
{
    private const int MaxLinkHops = 40;

    /// <summary>The production resolver: follows every symlink like <c>realpath(3)</c>.</summary>
    public static DeviceLinkResolver Default { get; } = Resolve;

    /// <inheritdoc cref="DeviceLinkResolver"/>
    public static string? Resolve(string linkPath)
    {
        try
        {
            return Directory.Exists(linkPath) ? Canonicalize(linkPath) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// Resolves every symlink in <paramref name="path"/>. sysfs links are relative
    /// (<c>../../../0000:03:00.0</c>) and pass through other links (<c>/sys/class/hwmon/hwmon3</c>), so resolving
    /// them lexically, as <see cref="Path.GetFullPath(string)"/> and <c>ResolveLinkTarget</c> do, lands in the
    /// wrong directory. This walks one component at a time and expands each link against the real directory.
    /// </summary>
    public static string Canonicalize(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS() && !OperatingSystem.IsFreeBSD())
        {
            return Path.GetFullPath(path);
        }

        if (!path.StartsWith('/'))
        {
            path = Path.Join(Directory.GetCurrentDirectory(), path);
        }

        var pending = new Stack<string>();
        PushSegments(pending, path);
        var current = "/";
        var hops = 0;
        while (pending.TryPop(out var segment))
        {
            if (segment == ".")
            {
                continue;
            }

            if (segment == "..")
            {
                // current is already canonical, so its lexical parent is its real parent.
                current = Path.GetDirectoryName(current) ?? "/";
                continue;
            }

            var candidate = current == "/" ? "/" + segment : current + "/" + segment;
            var target = new FileInfo(candidate).LinkTarget;
            if (target is null)
            {
                current = candidate;
                continue;
            }

            if (++hops > MaxLinkHops)
            {
                throw new IOException($"Too many levels of symbolic links in '{path}'.");
            }

            if (target.StartsWith('/'))
            {
                current = "/";
            }

            PushSegments(pending, target);
        }

        return current;
    }

    /// <summary>
    /// Last path segment: the kernel's device name (<c>0000:03:00.0</c>, <c>coretemp.0</c>, <c>nvme0</c>).
    /// </summary>
    public static string LastSegment(string path) =>
        Path.GetFileName(path.AsSpan().TrimEnd(['/', Path.DirectorySeparatorChar])).ToString();

    private static void PushSegments(Stack<string> pending, string path)
    {
        var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        for (var i = segments.Length - 1; i >= 0; i--)
        {
            pending.Push(segments[i]);
        }
    }
}
