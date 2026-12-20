using System.Xml;

namespace Helm.Platform.MacOS.SystemInfo;

internal enum PlistKind : byte
{
    String,
    Integer,
    Real,
    Date,
    Data,
    Boolean,
    Array,
    Dictionary,
}

/// <summary>One value of a property list. Scalars keep their XML text; booleans their value.</summary>
internal sealed class PlistNode
{
    private PlistNode(PlistKind kind) => Kind = kind;

    public PlistKind Kind { get; }

    /// <summary>Text of a string, integer, real, date or data value.</summary>
    public string? Text { get; private init; }

    public bool Boolean { get; private init; }

    public List<PlistNode>? Items { get; private init; }

    public Dictionary<string, PlistNode>? Entries { get; private init; }

    public static PlistNode Scalar(PlistKind kind, string text) => new(kind) { Text = text };

    public static PlistNode Bool(bool value) => new(PlistKind.Boolean) { Boolean = value };

    public static PlistNode Array(List<PlistNode> items) => new(PlistKind.Array) { Items = items };

    public static PlistNode Dict(Dictionary<string, PlistNode> entries) =>
        new(PlistKind.Dictionary) { Entries = entries };

    public PlistNode? this[string key] => Entries is not null && Entries.TryGetValue(key, out var value) ? value : null;

    /// <summary>The boolean value, or null when this is not a boolean.</summary>
    public bool? AsBoolean() => Kind == PlistKind.Boolean ? Boolean : null;

    public string? AsString() => Kind == PlistKind.String ? Text : null;
}

internal enum PlistFormat : byte
{
    Xml,

    /// <summary><c>bplist00</c>: not parsed (skipped with a diagnostic).</summary>
    Binary,

    /// <summary>Not a property list, or malformed XML.</summary>
    Invalid,
}

/// <summary>
/// A small reader for XML property lists (Apple's PropertyList-1.0 DTD) built on <see cref="XmlReader"/>, which is
/// trimming and Native AOT safe. The DTD is ignored and never fetched. Binary property lists are only detected.
/// </summary>
internal static class PropertyList
{
    /// <summary>launchd plists are a few KiB; larger files are not read.</summary>
    public const int MaxBytes = 1 << 20;

    private static readonly XmlReaderSettings Settings = new()
    {
        DtdProcessing = DtdProcessing.Ignore,
        XmlResolver = null,
        IgnoreComments = true,
        IgnoreProcessingInstructions = true,
        IgnoreWhitespace = true,
        MaxCharactersInDocument = MaxBytes,
    };

    public static PlistFormat Parse(ReadOnlySpan<byte> bytes, out PlistNode? root)
    {
        root = null;
        if (bytes.StartsWith("bplist"u8))
        {
            return PlistFormat.Binary;
        }

        try
        {
            using var stream = new MemoryStream(bytes.ToArray(), writable: false);
            using var reader = XmlReader.Create(stream, Settings);
            if (reader.MoveToContent() != XmlNodeType.Element || reader.Name != "plist")
            {
                return PlistFormat.Invalid;
            }

            if (reader.IsEmptyElement || !reader.Read() || reader.MoveToContent() != XmlNodeType.Element)
            {
                return PlistFormat.Invalid;
            }

            root = ReadValue(reader);
            return root is null ? PlistFormat.Invalid : PlistFormat.Xml;
        }
        catch (XmlException)
        {
            root = null;
            return PlistFormat.Invalid;
        }
    }

    /// <summary>Reads the value element the reader is on and moves past it; null for unknown elements.</summary>
    private static PlistNode? ReadValue(XmlReader reader)
    {
        switch (reader.Name)
        {
            case "dict":
                return ReadDictionary(reader);
            case "array":
                return ReadArray(reader);
            case "true":
            case "false":
                var value = reader.Name == "true";
                reader.Skip();
                return PlistNode.Bool(value);
            case "string":
                return PlistNode.Scalar(PlistKind.String, reader.ReadElementContentAsString());
            case "integer":
                return PlistNode.Scalar(PlistKind.Integer, reader.ReadElementContentAsString().Trim());
            case "real":
                return PlistNode.Scalar(PlistKind.Real, reader.ReadElementContentAsString().Trim());
            case "date":
                return PlistNode.Scalar(PlistKind.Date, reader.ReadElementContentAsString().Trim());
            case "data":
                return PlistNode.Scalar(PlistKind.Data, reader.ReadElementContentAsString().Trim());
            default:
                reader.Skip();
                return null;
        }
    }

    private static PlistNode ReadDictionary(XmlReader reader)
    {
        var entries = new Dictionary<string, PlistNode>(StringComparer.Ordinal);
        if (reader.IsEmptyElement)
        {
            reader.Read();
            return PlistNode.Dict(entries);
        }

        reader.Read();
        while (reader.MoveToContent() == XmlNodeType.Element)
        {
            if (reader.Name != "key")
            {
                throw new XmlException($"Expected <key> in <dict>, found <{reader.Name}>.");
            }

            var key = reader.ReadElementContentAsString();
            if (reader.MoveToContent() != XmlNodeType.Element)
            {
                throw new XmlException($"Key '{key}' has no value.");
            }

            if (ReadValue(reader) is { } value)
            {
                entries[key] = value; // the last duplicate wins, as in CFPropertyList
            }
        }

        reader.ReadEndElement();
        return PlistNode.Dict(entries);
    }

    private static PlistNode ReadArray(XmlReader reader)
    {
        var items = new List<PlistNode>();
        if (reader.IsEmptyElement)
        {
            reader.Read();
            return PlistNode.Array(items);
        }

        reader.Read();
        while (reader.MoveToContent() == XmlNodeType.Element)
        {
            if (ReadValue(reader) is { } value)
            {
                items.Add(value);
            }
        }

        reader.ReadEndElement();
        return PlistNode.Array(items);
    }
}
