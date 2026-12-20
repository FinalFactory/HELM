using Helm.Runtime.Settings;
using Helm.Runtime.Tests.Fakes;

namespace Helm.Runtime.Tests;

public sealed class SettingsStoreTests : IDisposable
{
    private readonly TempDirectory _dir = new();

    public void Dispose() => _dir.Dispose();

    [Fact]
    public void Missing_file_loads_defaults_and_writes_nothing()
    {
        var path = Path.Combine(_dir.Path, "sub", "settings.toml");
        using var store = new SettingsStore(path);

        var result = store.TryLoad();

        Assert.True(result.Succeeded);
        Assert.False(result.FileExists);
        Assert.Empty(result.Errors);
        SettingsTomlTests.AssertEquivalent(new HelmSettings(), result.Settings!);
        Assert.False(File.Exists(path));
        Assert.False(Directory.Exists(Path.GetDirectoryName(path)));
    }

    [Fact]
    public void Save_then_load_returns_every_setting()
    {
        using var store = new SettingsStore(_dir.File("settings.toml"));
        var settings = SettingsTomlTests.NonDefaultSettings();

        store.Save(settings);
        var loaded = store.Load();

        SettingsTomlTests.AssertEquivalent(settings, loaded);
    }

    [Fact]
    public void Format_is_the_file_text_and_Parse_reads_it_back()
    {
        var path = _dir.File("settings.toml");
        using var store = new SettingsStore(path);
        var settings = SettingsTomlTests.NonDefaultSettings();

        store.Save(settings);
        var text = SettingsStore.Format(settings);

        Assert.Equal(File.ReadAllText(path), text);
        var parsed = SettingsStore.Parse(text);
        Assert.True(parsed.Succeeded);
        SettingsTomlTests.AssertEquivalent(settings, parsed.Settings!);
        var invalid = new HelmSettings();
        invalid.Display.HistorySpan = "week";
        Assert.Throws<ArgumentException>(() => SettingsStore.Format(invalid));
    }

    [Fact]
    public void Save_is_atomic_and_leaves_no_temporary_files()
    {
        var path = _dir.File("settings.toml");
        using var store = new SettingsStore(path);
        File.WriteAllText(path, "# old content\n");

        store.Save(SettingsTomlTests.NonDefaultSettings());
        store.Save(new HelmSettings());

        Assert.Equal([path], Directory.GetFiles(_dir.Path));
        SettingsTomlTests.AssertEquivalent(new HelmSettings(), store.Load());
    }

    [Fact]
    public void Save_creates_the_directory()
    {
        var path = Path.Combine(_dir.Path, "a", "b", "settings.toml");
        using var store = new SettingsStore(path);

        store.Save(new HelmSettings());

        Assert.True(File.Exists(path));
    }

    [Fact]
    public void Save_rejects_invalid_settings_and_keeps_the_file()
    {
        var path = _dir.File("settings.toml");
        using var store = new SettingsStore(path);
        store.Save(new HelmSettings());
        var before = File.ReadAllText(path);
        var invalid = new HelmSettings();
        invalid.Collection.FastIntervalMilliseconds = 10;

        var ex = Assert.Throws<ArgumentException>(() => store.Save(invalid));

        Assert.Contains("collection.fast_interval_milliseconds", ex.Message, StringComparison.Ordinal);
        Assert.Equal(before, File.ReadAllText(path));
    }

    [Fact]
    public void Invalid_toml_is_reported_and_the_file_is_kept()
    {
        var path = _dir.File("settings.toml");
        const string Broken = "[collection\nfast_interval_milliseconds = = 3\n";
        File.WriteAllText(path, Broken);
        using var store = new SettingsStore(path);

        var result = store.TryLoad();
        var fallback = store.Load();

        Assert.False(result.Succeeded);
        Assert.True(result.FileExists);
        Assert.NotEmpty(result.Errors);
        Assert.All(result.Errors, e => Assert.StartsWith(path, e, StringComparison.Ordinal));
        SettingsTomlTests.AssertEquivalent(new HelmSettings(), fallback);
        Assert.Equal(Broken, File.ReadAllText(path));
    }

    [Fact]
    public void Wrong_value_type_is_reported()
    {
        var result = SettingsStore.Parse("[collection]\nfast_interval_milliseconds = \"fast\"\n");

        Assert.False(result.Succeeded);
        Assert.Single(result.Errors);
    }

    [Fact]
    public void Out_of_range_values_are_listed_by_path()
    {
        const string Text = """
            [collection]
            fast_interval_milliseconds = 10
            slow_interval_milliseconds = 0

            [display]
            accent = "red"

            [[alerts.rules]]
            id = "x"
            sensor = "cpu/utilization"
            duration_seconds = -1
            """;

        var result = SettingsStore.Parse(Text, "test.toml");

        Assert.False(result.Succeeded);
        Assert.Equal(4, result.Errors.Count);
        Assert.Contains(result.Errors, e => e.StartsWith("test.toml: collection.fast_interval_milliseconds", StringComparison.Ordinal));
        Assert.Contains(result.Errors, e => e.Contains("collection.slow_interval_milliseconds", StringComparison.Ordinal));
        Assert.Contains(result.Errors, e => e.Contains("display.accent", StringComparison.Ordinal));
        Assert.Contains(result.Errors, e => e.Contains("alerts.rules[0].duration_seconds", StringComparison.Ordinal));
    }

    [Fact]
    public void External_edit_raises_FileChanged_once_after_the_debounce()
    {
        var path = _dir.File("settings.toml");
        using var store = new SettingsStore(path) { Debounce = TimeSpan.FromMilliseconds(100) };
        store.Save(new HelmSettings());
        var changes = 0;
        store.FileChanged += () => Interlocked.Increment(ref changes);

        // An editor's save: several writes in a row.
        var edited = SettingsTomlTests.NonDefaultSettings();
        var text = SettingsToml.Serialize(edited);
        File.WriteAllText(path, text[..(text.Length / 2)]);
        File.WriteAllText(path, text);

        Wait.Until(() => Volatile.Read(ref changes) > 0, "FileChanged");
        Thread.Sleep(400);
        Assert.Equal(1, Volatile.Read(ref changes));
        SettingsTomlTests.AssertEquivalent(edited, store.Load());
    }

    [Fact]
    public void Editor_style_replace_raises_FileChanged()
    {
        var path = _dir.File("settings.toml");
        using var store = new SettingsStore(path) { Debounce = TimeSpan.FromMilliseconds(100) };
        store.Save(new HelmSettings());
        var changes = 0;
        store.FileChanged += () => Interlocked.Increment(ref changes);

        var temp = _dir.File("settings.toml.swp");
        File.WriteAllText(temp, "[collection]\nfast_interval_milliseconds = 2000\n");
        File.Move(temp, path, overwrite: true);

        Wait.Until(() => Volatile.Read(ref changes) > 0, "FileChanged");
        Assert.Equal(2000, store.Load().Collection.FastIntervalMilliseconds);
    }

    [Fact]
    public void Own_saves_do_not_raise_FileChanged()
    {
        var path = _dir.File("settings.toml");
        using var store = new SettingsStore(path) { Debounce = TimeSpan.FromMilliseconds(50) };
        var changes = 0;
        store.FileChanged += () => Interlocked.Increment(ref changes);

        store.Save(new HelmSettings());
        store.Save(SettingsTomlTests.NonDefaultSettings());
        Thread.Sleep(500);

        Assert.Equal(0, Volatile.Read(ref changes));
    }

    [Fact]
    public void No_events_after_dispose()
    {
        var path = _dir.File("settings.toml");
        var store = new SettingsStore(path) { Debounce = TimeSpan.FromMilliseconds(50) };
        var changes = 0;
        store.FileChanged += () => Interlocked.Increment(ref changes);
        store.Dispose();

        File.WriteAllText(path, "version = 1\n");
        Thread.Sleep(300);

        Assert.Equal(0, Volatile.Read(ref changes));
    }

    [Fact]
    public void Default_path_follows_the_platform_convention()
    {
        var path = SettingsStore.DefaultPath;

        Assert.EndsWith("settings.toml", path, StringComparison.Ordinal);
        Assert.True(Path.IsPathFullyQualified(path));
        if (OperatingSystem.IsWindows())
        {
            Assert.Equal(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "HELM",
                "settings.toml"), path);
            Assert.Equal(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "HELM", "history.bin"), HelmPaths.DefaultHistoryPath);
        }
        else if (OperatingSystem.IsLinux())
        {
            Assert.EndsWith(Path.Combine("helm", "settings.toml"), path, StringComparison.Ordinal);
            Assert.EndsWith(Path.Combine("helm", "history.bin"), HelmPaths.DefaultHistoryPath, StringComparison.Ordinal);
        }
    }
}
