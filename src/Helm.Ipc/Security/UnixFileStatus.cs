using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Helm.Ipc.Security;

/// <summary>Owner, group and mode of a path on Linux and macOS, without following a final symbolic link.</summary>
/// <param name="Uid">Owner user id.</param>
/// <param name="Gid">Owner group id.</param>
/// <param name="Mode">Permission bits, including set-id and sticky bits.</param>
/// <param name="FileType">The <c>S_IFMT</c> bits (<see cref="UnixFileStatus.Directory"/>, <see cref="UnixFileStatus.SymbolicLink"/>, …).</param>
internal readonly record struct UnixFileOwner(uint Uid, uint Gid, UnixFileMode Mode, int FileType)
{
    public bool IsDirectory => FileType == UnixFileStatus.Directory;

    public bool IsSymbolicLink => FileType == UnixFileStatus.SymbolicLink;
}

/// <summary>
/// <c>statx</c> (Linux, a layout that is the same on every architecture) and <c>lstat</c> (macOS, 64-bit inode
/// layout). .NET has no API for the owner of a file.
/// </summary>
[UnsupportedOSPlatform("windows")]
internal static partial class UnixFileStatus
{
    public const int Directory = 0x4000;
    public const int SymbolicLink = 0xA000;
    public const int Socket = 0xC000;

    private const int AtFdCwd = -100;
    private const int AtSymlinkNoFollow = 0x100;
    private const uint StatxBasicStats = 0x7FF;

    /// <summary>The effective user id of this process.</summary>
    public static uint EffectiveUserId => GetEffectiveUserId();

    /// <summary>Owner and mode of <paramref name="path"/>, or false when it does not exist or cannot be read.</summary>
    public static unsafe bool TryGet(string path, out UnixFileOwner owner)
    {
        ArgumentNullException.ThrowIfNull(path);
        owner = default;
        var buffer = stackalloc byte[256];
        new Span<byte>(buffer, 256).Clear();
        try
        {
            if (OperatingSystem.IsLinux())
            {
                // struct statx: u32 mask @0, u32 blksize @4, u64 attributes @8, u32 nlink @16, u32 uid @20,
                // u32 gid @24, u16 mode @28.
                if (Statx(AtFdCwd, path, AtSymlinkNoFollow, StatxBasicStats, buffer) != 0)
                {
                    return false;
                }

                owner = Create(*(uint*)(buffer + 20), *(uint*)(buffer + 24), *(ushort*)(buffer + 28));
                return true;
            }

            if (OperatingSystem.IsMacOS())
            {
                // struct stat (64-bit inodes): i32 dev @0, u16 mode @4, u16 nlink @6, u64 ino @8, u32 uid @16,
                // u32 gid @20. x64 needs the $INODE64 variant for this layout; arm64 has only this one.
                var result = RuntimeInformation.ProcessArchitecture == Architecture.X64
                    ? LStatInode64(path, buffer)
                    : LStat(path, buffer);
                if (result != 0)
                {
                    return false;
                }

                owner = Create(*(uint*)(buffer + 16), *(uint*)(buffer + 20), *(ushort*)(buffer + 4));
                return true;
            }
        }
        catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException)
        {
            // An old C library without statx: the owner cannot be checked.
        }

        return false;
    }

    private static UnixFileOwner Create(uint uid, uint gid, ushort mode) =>
        new(uid, gid, (UnixFileMode)(mode & 0xFFF), mode & 0xF000);

    [LibraryImport("libc", EntryPoint = "statx", StringMarshalling = StringMarshalling.Utf8)]
    private static unsafe partial int Statx(int directory, string path, int flags, uint mask, byte* buffer);

    [LibraryImport("libc", EntryPoint = "lstat", StringMarshalling = StringMarshalling.Utf8)]
    private static unsafe partial int LStat(string path, byte* buffer);

    [LibraryImport("libc", EntryPoint = "lstat$INODE64", StringMarshalling = StringMarshalling.Utf8)]
    private static unsafe partial int LStatInode64(string path, byte* buffer);

    [LibraryImport("libc", EntryPoint = "geteuid")]
    private static partial uint GetEffectiveUserId();
}
