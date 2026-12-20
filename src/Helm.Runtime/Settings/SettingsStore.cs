using System.Text;
using Tomlyn;

namespace Helm.Runtime.Settings;

/// <summary>What <see cref="SettingsStore.TryLoad"/> found.</summary>
/// <param name="Settings">The loaded settings, defaults when the file is missing, or null when it is invalid.</param>
/// <param name="Errors">Why the file could not be used (syntax or validation errors); empty on success.</param>
/// <param name="FileExists">Whether the file exists.</param>
public sealed record SettingsLoadResult(HelmSettings? Settings, IReadOnlyList<string> Errors, bool FileExists)
{
    public bool Succeeded => Settings is not null;
}

/// <summary>
/// Loads, saves and watches the TOML settings file (spec section 11: one human-readable file, edited by the UI or by
/// hand). A missing file means defaults and is not created until <see cref="Save"/>. An invalid file is never
/// overwritten by loading: the caller keeps its current settings and shows the errors.
/// </summary>
/// <remarks>
/// Thread-safe. <see cref="FileChanged"/> is raised on a thread-pool thread, debounced, and only when the content
/// differs from what this store last read or wrote, so its own saves never come back as changes.
/// </remarks>
public sealed class SettingsStore : IDisposable
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private readonly Lock _lock = new();
    private readonly string _directory;
    private readonly string _fileName;
    private FileSystemWatcher? _watcher;
    private Timer? _debounce;
    private Action? _fileChanged;
    private string? _knownText;
    private bool _disposed;

    public SettingsStore(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        Path = System.IO.Path.GetFullPath(path);
        _directory = System.IO.Path.GetDirectoryName(Path) ??
            throw new ArgumentException("The settings path has no directory.", nameof(path));
        _fileName = System.IO.Path.GetFileName(Path);
    }

    /// <summary>
    /// Platform default: Windows <c>%APPDATA%\HELM\settings.toml</c>, Linux <c>$XDG_CONFIG_HOME/helm/settings.toml</c>
    /// (fallback <c>~/.config/helm</c>), macOS <c>~/Library/Application Support/HELM/settings.toml</c>.
    /// </summary>
    public static string DefaultPath => System.IO.Path.Combine(HelmPaths.ConfigDirectory, "settings.toml");

    /// <summary>Full path of the file.</summary>
    public string Path { get; }

    /// <summary>How long the file must stay quiet after a change before <see cref="FileChanged"/> is raised.</summary>
    public TimeSpan Debounce { get; init; } = TimeSpan.FromMilliseconds(300);

    /// <summary>
    /// Raised when someone else changed the file (an editor, another HELM process). Watching starts with the first
    /// subscriber; it creates the settings directory if it does not exist yet.
    /// </summary>
    public event Action? FileChanged
    {
        add
        {
            lock (_lock)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                _fileChanged += value;
                StartWatching();
            }
        }
        remove
        {
            lock (_lock)
            {
                _fileChanged -= value;
            }
        }
    }

    /// <summary>Loads the settings: defaults when the file is missing or invalid (see <see cref="TryLoad"/> for the errors).</summary>
    public HelmSettings Load() => TryLoad().Settings ?? new HelmSettings();

    /// <summary>Reads and validates the file. Never writes.</summary>
    public SettingsLoadResult TryLoad()
    {
        string text;
        try
        {
            text = File.ReadAllText(Path, Utf8NoBom);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            Remember(null);
            return new SettingsLoadResult(new HelmSettings(), [], FileExists: false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new SettingsLoadResult(null, [$"{Path}: cannot be read: {ex.Message}"], FileExists: true);
        }

        Remember(text);
        return Parse(text, Path);
    }

    /// <summary>
    /// The settings file text (TOML) of <paramref name="settings"/>, exactly as <see cref="Save"/> writes it. Settings
    /// cross the collector socket in this form, so a new setting needs no protocol change.
    /// </summary>
    /// <exception cref="ArgumentException">The settings are invalid (see <see cref="SettingsValidator"/>).</exception>
    public static string Format(HelmSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var errors = SettingsValidator.Validate(settings);
        if (errors.Count > 0)
        {
            throw new ArgumentException("Invalid settings: " + string.Join(" ", errors), nameof(settings));
        }

        return SettingsToml.Serialize(settings);
    }

    /// <summary>Parses and validates settings text (the loader, the collector socket, tests).</summary>
    public static SettingsLoadResult Parse(string text, string sourceName = "settings.toml")
    {
        ArgumentNullException.ThrowIfNull(text);
        HelmSettings settings;
        try
        {
            settings = SettingsToml.Deserialize(text);
        }
        catch (TomlException ex)
        {
            return new SettingsLoadResult(null, [$"{sourceName}: {ex.Message}"], FileExists: true);
        }

        var errors = SettingsValidator.Validate(settings);
        return errors.Count == 0
            ? new SettingsLoadResult(settings, [], FileExists: true)
            : new SettingsLoadResult(null, [.. errors.Select(e => $"{sourceName}: {e}")], FileExists: true);
    }

    /// <summary>
    /// Writes the settings atomically: to a temporary file in the same directory, then renamed over the old file, so
    /// a crash or a reader never sees a half-written file.
    /// </summary>
    /// <exception cref="ArgumentException">The settings are invalid (see <see cref="SettingsValidator"/>).</exception>
    /// <exception cref="IOException">The file could not be written.</exception>
    public void Save(HelmSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var text = Format(settings);
        Directory.CreateDirectory(_directory);
        var temp = System.IO.Path.Combine(_directory,
            $".{_fileName}.{Environment.ProcessId.ToString(CultureInfo.InvariantCulture)}.{Guid.NewGuid():N}.tmp");
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                var bytes = Utf8NoBom.GetBytes(text);
                stream.Write(bytes);
                // Flushed to the disk before the rename, so a power loss leaves the old or the new file, never an empty one.
                stream.Flush(flushToDisk: true);
            }

            // Remembered before the rename: the watcher may report the change before File.Move returns.
            Remember(text);
            File.Move(temp, Path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp))
            {
                File.Delete(temp);
            }
        }
    }

    public void Dispose()
    {
        FileSystemWatcher? watcher;
        Timer? debounce;
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            watcher = _watcher;
            debounce = _debounce;
            _watcher = null;
            _debounce = null;
            _fileChanged = null;
        }

        watcher?.Dispose();
        debounce?.Dispose();
    }

    private void Remember(string? text)
    {
        lock (_lock)
        {
            _knownText = text;
        }
    }

    // Caller holds _lock.
    private void StartWatching()
    {
        if (_watcher is not null)
        {
            return;
        }

        Directory.CreateDirectory(_directory);
        _debounce = new Timer(static state => ((SettingsStore)state!).OnQuiet(), this, Timeout.Infinite,
            Timeout.Infinite);
        // The directory, not the file: editors save by writing a new file and renaming it over the old one.
        var watcher = new FileSystemWatcher(_directory, _fileName)
        {
            NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size |
                NotifyFilters.CreationTime,
        };
        watcher.Changed += OnFileEvent;
        watcher.Created += OnFileEvent;
        watcher.Deleted += OnFileEvent;
        watcher.Renamed += OnFileEvent;
        watcher.Error += (_, _) => OnFileEvent(null, null);
        watcher.EnableRaisingEvents = true;
        _watcher = watcher;
    }

    private void OnFileEvent(object? sender, FileSystemEventArgs? e)
    {
        lock (_lock)
        {
            // Restarted on every event: an editor's save is several events in a row.
            _debounce?.Change(Debounce, Timeout.InfiniteTimeSpan);
        }
    }

    private void OnQuiet()
    {
        string? text;
        try
        {
            text = File.Exists(Path) ? File.ReadAllText(Path, Utf8NoBom) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Still being written by someone else: look again after the next quiet period.
            lock (_lock)
            {
                _debounce?.Change(Debounce, Timeout.InfiniteTimeSpan);
            }

            return;
        }

        Action? handler;
        lock (_lock)
        {
            if (_disposed || string.Equals(text, _knownText, StringComparison.Ordinal))
            {
                return;
            }

            _knownText = text;
            handler = _fileChanged;
        }

        handler?.Invoke();
    }
}
