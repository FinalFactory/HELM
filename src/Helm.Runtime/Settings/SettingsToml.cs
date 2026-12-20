using System.Text.Json;
using System.Text.Json.Serialization;
using Tomlyn;
using Tomlyn.Serialization;

namespace Helm.Runtime.Settings;

/// <summary>
/// Source-generated TOML mapping of <see cref="HelmSettings"/>. Generated metadata instead of reflection keeps the
/// settings Native AOT and trimming safe. Keys and enum values are snake_case (<c>run_mode = "with_ui"</c>), the
/// TOML habit; unknown keys are ignored, so a file written by a newer HELM still loads.
/// </summary>
[TomlSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower,
    PreferredObjectCreationHandling = JsonObjectCreationHandling.Replace,
    DottedKeyHandling = TomlDottedKeyHandling.Literal,
    WriteIndented = true,
    Converters =
    [
        typeof(TomlEnumConverter<RunMode>),
        typeof(TomlEnumConverter<Density>),
        typeof(TomlEnumConverter<NetworkUnit>),
        typeof(TomlEnumConverter<TemperatureUnit>),
        typeof(TomlEnumConverter<AlertCondition>),
        typeof(TomlEnumConverter<TracingMode>),
        typeof(TomlEnumConverter<AlertSeverity>),
    ])]
[TomlSerializable(typeof(HelmSettings))]
internal sealed partial class SettingsTomlContext : TomlSerializerContext;

/// <summary>Text form of the settings file. The one place that knows the TOML mapping.</summary>
internal static class SettingsToml
{
    public static string Serialize(HelmSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return TomlSerializer.Serialize(settings, SettingsTomlContext.Default.HelmSettings);
    }

    /// <exception cref="TomlException">The text is not valid TOML or a value has the wrong type.</exception>
    public static HelmSettings Deserialize(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return TomlSerializer.Deserialize(text, SettingsTomlContext.Default.HelmSettings) ?? new HelmSettings();
    }
}

/// <summary>
/// Writes an enum as its snake_case name and reads any spelling of a name (<c>with_ui</c>, <c>WithUi</c>,
/// <c>withui</c>). Numbers are rejected: they are not readable in a hand-edited file and silently change meaning if
/// members are ever reordered.
/// </summary>
internal sealed class TomlEnumConverter<TEnum> : TomlConverter<TEnum>
    where TEnum : struct, Enum
{
    public override TEnum Read(TomlReader reader)
    {
        ArgumentNullException.ThrowIfNull(reader);
        if (reader.TokenType == TomlTokenType.String && TryParse(reader.GetString(), out var value))
        {
            reader.Read();
            return value;
        }

        throw reader.CreateException(
            $"Expected one of {string.Join(", ", Enum.GetNames<TEnum>().Select(Name))} for {typeof(TEnum).Name}.");
    }

    public override void Write(TomlWriter writer, TEnum value)
    {
        ArgumentNullException.ThrowIfNull(writer);
        if (!Enum.IsDefined(value))
        {
            throw new TomlException($"{value} is not a defined {typeof(TEnum).Name}.");
        }

        writer.WriteStringValue(Name(value.ToString()));
    }

    internal static bool TryParse(string? text, out TEnum value)
    {
        value = default;
        var name = text?.Replace("_", "", StringComparison.Ordinal).Trim();
        return !string.IsNullOrEmpty(name) && char.IsAsciiLetter(name[0]) && !name.Contains(',', StringComparison.Ordinal) &&
            Enum.TryParse(name, ignoreCase: true, out value) && Enum.IsDefined(value);
    }

    private static string Name(string member) => JsonNamingPolicy.SnakeCaseLower.ConvertName(member);
}
