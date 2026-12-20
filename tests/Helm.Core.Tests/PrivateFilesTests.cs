using Helm.Core.Diagnosis;
using Helm.Core.History;

namespace Helm.Core.Tests;

/// <summary>History and incidents hold every application's paths and usage: on Linux and macOS only the owner may read them.</summary>
public sealed class PrivateFilesTests : IDisposable
{
    private const UnixFileMode OwnerDirectory = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    private const UnixFileMode OwnerFile = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "helm-private-" + Guid.NewGuid().ToString("N")[..8]);

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public void Incident_and_history_files_and_their_new_folders_are_owner_only()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var incidents = Path.Combine(_root, "state", "incidents.bin");
        IncidentFile.Save(incidents, [], IncidentRecorderOptions.DefaultMaxFileBytes);
        var history = Path.Combine(_root, "history", "history.bin");
        using (new HistoryStore(new HistoryStoreOptions { FilePath = history, MaxFileBytes = 1 << 20 }))
        {
        }

        Assert.Equal(OwnerFile, File.GetUnixFileMode(incidents));
        Assert.Equal(OwnerDirectory, File.GetUnixFileMode(Path.GetDirectoryName(incidents)!));
        Assert.Equal(OwnerFile, File.GetUnixFileMode(history));
        Assert.Equal(OwnerDirectory, File.GetUnixFileMode(Path.GetDirectoryName(history)!));
    }

    [Fact]
    public void An_existing_default_folder_is_made_owner_only()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        Directory.CreateDirectory(_root);
        File.SetUnixFileMode(_root, OwnerDirectory | UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
            UnixFileMode.OtherRead | UnixFileMode.OtherExecute);

        PrivateFiles.EnsurePrivateDirectory(_root);

        Assert.Equal(OwnerDirectory, File.GetUnixFileMode(_root));
    }
}
