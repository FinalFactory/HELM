using Helm.Runtime.Settings;

namespace Helm.Ipc;

/// <summary>
/// Settings travel as the text of the settings file (TOML): the same mapping as on disk, so a field added to
/// <see cref="HelmSettings"/> crosses the socket without a protocol change, and the receiver validates it with the
/// same rules as a hand-edited file.
/// </summary>
internal static class SettingsText
{
    /// <summary>The TOML text of <paramref name="settings"/> (<see cref="SettingsStore.Format"/>).</summary>
    public static string Format(HelmSettings settings) => SettingsStore.Format(settings);

    /// <summary>Parses and validates settings text (the same checks as for the settings file).</summary>
    public static SettingsLoadResult Parse(string text) => SettingsStore.Parse(text, "collector settings");
}
