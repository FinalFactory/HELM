using System.IO.MemoryMappedFiles;
using Helm.Core.Sensors;

namespace Helm.Core.History;

/// <summary>
/// Opens or creates the history file. Problems never crash the caller: a file in use or not writable leaves history
/// in memory only, and a mismatched or corrupt file is kept as <c>&lt;file&gt;.bak</c> and replaced by a fresh one.
/// </summary>
internal static class HistoryFile
{
    public sealed record Opened(MemoryMappedFile Map, bool Fresh, SensorId?[] Directory);

    /// <returns>The mapped file, or null (with <paramref name="diagnostic"/>) when history must stay in memory.</returns>
    public static Opened? Open(string path, HistoryLayout layout, out string? diagnostic)
    {
        diagnostic = null;
        string fullPath;
        FileStream? stream = null;
        try
        {
            fullPath = Path.GetFullPath(path);
            var folder = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(folder))
            {
                PrivateFiles.CreateDirectory(folder);
            }

            // FileShare.None: two writers on one file would interleave buckets. A second HELM instance keeps its
            // history in memory instead (on Unix .NET implements this with an advisory flock).
            stream = OpenStream(fullPath, FileMode.OpenOrCreate);
            var ids = new SensorId?[layout.SensorCapacity];
            string? recovered = null;
            if (stream.Length > 0)
            {
                var problem = Validate(stream, layout, ids);
                if (problem is not null)
                {
                    stream.Dispose();
                    stream = null;
                    var backup = fullPath + ".bak";
                    File.Move(fullPath, backup, overwrite: true);
                    recovered = $"History file '{fullPath}' was not usable ({problem}); it was kept as '{backup}' " +
                        "and a new one was started.";
                    Array.Clear(ids);
                    stream = OpenStream(fullPath, FileMode.CreateNew);
                }
            }

            var fresh = stream.Length == 0;
            var map = MemoryMappedFile.CreateFromFile(stream, mapName: null, layout.TotalBytes,
                MemoryMappedFileAccess.ReadWrite, HandleInheritability.None, leaveOpen: false);
            stream = null;
            diagnostic = recovered;
            return new Opened(map, fresh, ids);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException
            or NotSupportedException)
        {
            stream?.Dispose();
            diagnostic = $"History file '{path}' could not be opened ({e.Message}); history is kept in memory only.";
            return null;
        }
    }

    private static FileStream OpenStream(string path, FileMode mode) =>
        new(path, PrivateFiles.Options(mode, FileAccess.ReadWrite, FileShare.None, bufferSize: 1));

    private static string? Validate(FileStream stream, HistoryLayout layout, SensorId?[] ids)
    {
        if (stream.Length < HistoryLayout.HeaderBytes)
        {
            return "file too short";
        }

        var header = new byte[HistoryLayout.HeaderBytes];
        stream.Position = 0;
        stream.ReadExactly(header);
        var problem = layout.CheckHeader(header, stream.Length);
        if (problem is not null)
        {
            return problem;
        }

        var directory = new byte[layout.SensorCapacity * HistoryLayout.DirectoryEntryBytes];
        stream.Position = HistoryLayout.DirectoryOffset;
        stream.ReadExactly(directory);
        return layout.ParseDirectory(directory, ids);
    }
}
