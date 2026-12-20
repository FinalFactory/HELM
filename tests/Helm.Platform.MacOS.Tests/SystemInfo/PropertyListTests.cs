using System.Text;
using Helm.Platform.MacOS.SystemInfo;

namespace Helm.Platform.MacOS.Tests.SystemInfo;

public sealed class PropertyListTests
{
    /// <summary>The shape of a real third-party LaunchAgent (with the DOCTYPE, which must not be fetched).</summary>
    internal const string AgentPlist = """
        <?xml version="1.0" encoding="UTF-8"?>
        <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
        <plist version="1.0">
        <dict>
        	<key>Label</key>
        	<string>com.example.updater</string>
        	<!-- a comment -->
        	<key>ProgramArguments</key>
        	<array>
        		<string>/Applications/Example.app/Contents/MacOS/updater</string>
        		<string>--background</string>
        		<string>a &amp; b</string>
        	</array>
        	<key>RunAtLoad</key>
        	<true/>
        	<key>StartInterval</key>
        	<integer>3600</integer>
        	<key>EnvironmentVariables</key>
        	<dict>
        		<key>LANG</key>
        		<string>en_US.UTF-8</string>
        	</dict>
        	<key>Empty</key>
        	<string/>
        	<key>EmptyArray</key>
        	<array/>
        	<key>EmptyDict</key>
        	<dict/>
        	<key>Ratio</key>
        	<real>0.5</real>
        	<key>When</key>
        	<date>2026-10-11T00:00:00Z</date>
        	<key>Blob</key>
        	<data>AAEC</data>
        	<key>Disabled</key>
        	<false/>
        </dict>
        </plist>
        """;

    [Fact]
    public void Xml_plist_is_read_into_typed_nodes()
    {
        Assert.Equal(PlistFormat.Xml, PropertyList.Parse(Encoding.UTF8.GetBytes(AgentPlist), out var root));

        Assert.NotNull(root);
        Assert.Equal(PlistKind.Dictionary, root.Kind);
        Assert.Equal("com.example.updater", root["Label"]!.AsString());
        Assert.Equal(["/Applications/Example.app/Contents/MacOS/updater", "--background", "a & b"],
            root["ProgramArguments"]!.Items!.Select(i => i.Text));
        Assert.True(root["RunAtLoad"]!.AsBoolean());
        Assert.False(root["Disabled"]!.AsBoolean());
        Assert.Equal((PlistKind.Integer, "3600"), (root["StartInterval"]!.Kind, root["StartInterval"]!.Text));
        Assert.Equal("en_US.UTF-8", root["EnvironmentVariables"]!["LANG"]!.AsString());
        Assert.Equal(string.Empty, root["Empty"]!.AsString());
        Assert.Empty(root["EmptyArray"]!.Items!);
        Assert.Empty(root["EmptyDict"]!.Entries!);
        Assert.Equal(PlistKind.Real, root["Ratio"]!.Kind);
        Assert.Equal(PlistKind.Date, root["When"]!.Kind);
        Assert.Equal("AAEC", root["Blob"]!.Text);
        Assert.Null(root["Missing"]);
        Assert.Null(root["Label"]!.AsBoolean());
    }

    [Fact]
    public void Binary_plist_is_detected_and_not_parsed()
    {
        var bytes = "bplist00Ñ\u0001\u0002"u8.ToArray();

        Assert.Equal(PlistFormat.Binary, PropertyList.Parse(bytes, out var root));
        Assert.Null(root);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not xml")]
    [InlineData("<html><body/></html>")]
    [InlineData("<plist><dict><key>a</key></dict></plist>")]
    [InlineData("<plist><dict><string>no key</string></dict></plist>")]
    [InlineData("<plist><dict><key>a</key><string>unclosed</dict></plist>")]
    [InlineData("<plist/>")]
    public void Malformed_input_is_invalid(string text)
    {
        Assert.Equal(PlistFormat.Invalid, PropertyList.Parse(Encoding.UTF8.GetBytes(text), out var root));
        Assert.Null(root);
    }

    [Fact]
    public void External_entities_are_not_resolved()
    {
        const string text = """
            <?xml version="1.0"?>
            <!DOCTYPE plist [ <!ENTITY xxe SYSTEM "file:///etc/passwd"> ]>
            <plist><dict><key>Label</key><string>&xxe;</string></dict></plist>
            """;

        // DTD processing is ignored, so the undeclared entity is an error rather than a file read.
        Assert.Equal(PlistFormat.Invalid, PropertyList.Parse(Encoding.UTF8.GetBytes(text), out _));
    }

    [Fact]
    public void Duplicate_keys_keep_the_last_value_and_unknown_elements_are_skipped()
    {
        const string text = "<plist><dict><key>A</key><string>1</string><key>A</key><string>2</string>" +
            "<key>B</key><unknown>x</unknown><key>C</key><true/></dict></plist>";

        Assert.Equal(PlistFormat.Xml, PropertyList.Parse(Encoding.UTF8.GetBytes(text), out var root));

        Assert.Equal("2", root!["A"]!.Text);
        Assert.Null(root["B"]);
        Assert.True(root["C"]!.AsBoolean());
    }
}
