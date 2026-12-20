using Helm.Platform.Windows.Providers;

namespace Helm.Platform.Windows.Tests.Providers;

public class GpuInstanceNamesTests
{
    [Theory]
    [InlineData("pid_102004_luid_0x00000000_0x0001b1d7_phys_0_eng_3_engtype_copy", 0x0001B1D7UL, 0, 3,
        (int)GpuEngineType.Copy)]
    [InlineData("pid_4_luid_0x00000001_0x0000D1F2_phys_1_eng_12_engtype_3D", 0x1_0000D1F2UL, 1, 12,
        (int)GpuEngineType.ThreeD)]
    [InlineData("pid_8_luid_0x00000000_0x0001c747_phys_0_eng_9_engtype_video decode 1", 0x0001C747UL, 0, 9,
        (int)GpuEngineType.VideoDecode)]
    [InlineData("pid_8_luid_0x00000000_0x0001c747_phys_0_eng_6_engtype_VideoEncode", 0x0001C747UL, 0, 6,
        (int)GpuEngineType.VideoEncode)]
    [InlineData("pid_8_luid_0x00000000_0x0001c747_phys_0_eng_2_engtype_compute 0", 0x0001C747UL, 0, 2,
        (int)GpuEngineType.Compute)]
    [InlineData("pid_8_luid_0x00000000_0x0001c747_phys_0_eng_2_engtype_Compute_1", 0x0001C747UL, 0, 2,
        (int)GpuEngineType.Compute)]
    [InlineData("pid_8_luid_0x00000000_0x0001b1d7_phys_0_eng_8_engtype_ofa_0", 0x0001B1D7UL, 0, 8,
        (int)GpuEngineType.Other)]
    [InlineData("pid_8_luid_0x00000000_0x0001c747_phys_0_eng_7_engtype_high priority 3d", 0x0001C747UL, 0, 7,
        (int)GpuEngineType.Other)]
    [InlineData("luid_0xFFFFFFFF_0xFFFFFFFF_phys_0_eng_0_engtype_", 0xFFFFFFFF_FFFFFFFFUL, 0, 0,
        (int)GpuEngineType.Other)]
    // The engine type is passed as int: xUnit test methods are public and GpuEngineType is internal.
    public void TryParseEngine_reads_all_parts(string name, ulong luid, int physical, int engine, int type)
    {
        Assert.True(GpuInstanceNames.TryParseEngine(name, out var instance));
        Assert.Equal(new GpuEngineInstance(luid, physical, engine, (GpuEngineType)type), instance);
    }

    [Theory]
    [InlineData("pid_102004_luid_0x00000000_0x0001b1d7_phys_0_eng_3_engtype_copy", 102004)]
    [InlineData("pid_0_luid_0x00000000_0x0001b1d7_phys_0", 0)]
    [InlineData("PID_4294_luid_0x00000000_0x0001b1d7_phys_0", 4294)]
    public void TryParseProcessId_reads_the_leading_pid(string name, int pid)
    {
        Assert.True(GpuInstanceNames.TryParseProcessId(name, out var parsed));
        Assert.Equal(pid, parsed);
    }

    [Theory]
    [InlineData("")]
    [InlineData("luid_0x00000000_0x0001b1d7_phys_0")]
    [InlineData("pid__luid_0x00000000_0x0001b1d7_phys_0")]
    [InlineData("pid_12")]
    [InlineData("pid_99999999999_luid_0x00000000_0x0001b1d7_phys_0")]
    [InlineData("pid_x1_luid_0x00000000_0x0001b1d7_phys_0")]
    public void TryParseProcessId_rejects_names_without_a_pid(string name) =>
        Assert.False(GpuInstanceNames.TryParseProcessId(name, out _));

    [Theory]
    [InlineData("pid_1_luid_0x00000000_0x0001b1d7_phys_0_eng_3_engtype_Copy", "Copy")]
    [InlineData("pid_1_luid_0x00000000_0x0001b1d7_phys_0_eng_9_engtype_Video Decode 1", "Video Decode 1")]
    [InlineData("pid_1_luid_0x00000000_0x0001b1d7_phys_0_eng_9_engtype_", "")]
    [InlineData("luid_0x00000000_0x0001b1d7_phys_0", "")]
    public void EngineTypeName_is_the_text_after_engtype(string name, string type) =>
        Assert.Equal(type, GpuInstanceNames.EngineTypeName(name).ToString());

    [Fact]
    public void Name_cache_returns_the_process_id_from_parsed_and_cached_names()
    {
        var cache = new EngineNameCache();
        string[] names =
        [
            "pid_10_luid_0x00000000_0x0001b1d7_phys_0_eng_0_engtype_3D",
            "luid_0x00000000_0x0001b1d7_phys_0_eng_1_engtype_Copy",
        ];
        for (var pass = 0; pass < 2; pass++)
        {
            Assert.True(cache.TryParse(0, names[0], out _, out var first));
            Assert.Equal(10, first);
            Assert.True(cache.TryParse(1, names[1], out _, out var second));
            Assert.Equal(-1, second);
            cache.EndPass(2);
            Assert.Equal(pass == 0 ? 2 : 0, cache.ParsedInPass);
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("_Total")]
    [InlineData("pid_1_luid_0x0_phys_0_eng_0_engtype_3D")]
    [InlineData("pid_1_luid_00000000_0x00000001_phys_0_eng_0_engtype_3D")]
    [InlineData("pid_1_luid_0x000000001_0x00000001_phys_0_eng_0_engtype_3D")]
    [InlineData("pid_1_luid_0x00000000_0x00000001_phys__eng_0_engtype_3D")]
    [InlineData("pid_1_luid_0x00000000_0x00000001_phys_0_eng_x_engtype_3D")]
    [InlineData("pid_1_luid_0x00000000_0x00000001_phys_0_eng_0")]
    [InlineData("luid_0x00000000_0x00000001_phys_0")]
    public void TryParseEngine_rejects_malformed_names(string name) =>
        Assert.False(GpuInstanceNames.TryParseEngine(name, out _));

    [Theory]
    [InlineData("luid_0x00000000_0x0001b1d7_phys_0", 0x0001B1D7UL, 0)]
    [InlineData("luid_0x00000002_0x0000ABCD_phys_1", 0x2_0000ABCDUL, 1)]
    public void TryParseAdapter_reads_memory_instances(string name, ulong luid, int physical)
    {
        Assert.True(GpuInstanceNames.TryParseAdapter(name, out var parsedLuid, out var parsedPhysical));
        Assert.Equal(luid, parsedLuid);
        Assert.Equal(physical, parsedPhysical);
    }

    [Theory]
    [InlineData("phys_0")]
    [InlineData("luid_0x00000000_phys_0")]
    [InlineData("luid_0x00000000_0x0001b1d7")]
    public void TryParseAdapter_rejects_malformed_names(string name) =>
        Assert.False(GpuInstanceNames.TryParseAdapter(name, out _, out _));

    [Fact]
    public void CombineLuid_matches_instance_name_order()
    {
        Assert.True(GpuInstanceNames.TryParseAdapter("luid_0x00000001_0x80000002_phys_0", out var luid, out _));
        Assert.Equal(GpuInstanceNames.CombineLuid(1, 0x80000002), luid);
    }

    [Fact]
    public void Parsing_does_not_allocate()
    {
        const string name = "pid_102004_luid_0x00000000_0x0001b1d7_phys_0_eng_6_engtype_video encode 7";
        Assert.True(GpuInstanceNames.TryParseEngine(name, out _));

        // Warmed up first: under a parallel test load, tiering the loop could otherwise be counted.
        var allocated = Sources.SourceTestHelpers.MeasureAllocations(() =>
        {
            for (var i = 0; i < 1000; i++)
            {
                _ = GpuInstanceNames.TryParseEngine(name, out _);
                _ = GpuInstanceNames.TryParseAdapter("luid_0x00000000_0x0001b1d7_phys_0", out _, out _);
                _ = GpuInstanceNames.TryParseProcessId(name, out _);
                _ = GpuInstanceNames.EngineTypeName(name);
            }
        }, iterations: 5);

        Assert.Equal(0, allocated);
    }

    [Fact]
    public void Name_cache_parses_only_names_that_changed()
    {
        string[] first = [Engine(1, 0), Engine(1, 1), Engine(2, 0), "_Total"];
        string[] second = [Engine(1, 0), Engine(3, 4), Engine(1, 1), Engine(2, 0), "_Total"];
        var cache = new EngineNameCache();

        Pass(cache, first);
        Assert.Equal(4, cache.ParsedInPass);

        Pass(cache, first);
        Assert.Equal(0, cache.ParsedInPass);

        // A process started: everything from its position on is parsed again.
        Pass(cache, second);
        Assert.Equal(4, cache.ParsedInPass);

        Pass(cache, second);
        Assert.Equal(0, cache.ParsedInPass);

        // A process exited at the end: nothing to parse, the list is shorter.
        Pass(cache, second[..2]);
        Assert.Equal(0, cache.ParsedInPass);
        Assert.Equal(2, cache.Count);

        Pass(cache, []);
        Assert.Equal(0, cache.Count);
    }

    [Fact]
    public void Name_cache_grows_and_then_allocates_nothing()
    {
        var names = Enumerable.Range(0, 1000).Select(static i => Engine(i, i % 40)).ToArray();
        var cache = new EngineNameCache();
        Pass(cache, names);
        // Second pass warms up the cache-hit code path before measuring steady-state allocations.
        Pass(cache, names);

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var pass = 0; pass < 10; pass++)
        {
            for (var i = 0; i < names.Length; i++)
            {
                _ = cache.TryParse(i, names[i], out _);
            }

            cache.EndPass(names.Length);
        }

        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
        Assert.Equal(0, cache.ParsedInPass);
    }

    private static void Pass(EngineNameCache cache, string[] names)
    {
        for (var i = 0; i < names.Length; i++)
        {
            var cached = cache.TryParse(i, names[i], out var instance);
            var parsed = GpuInstanceNames.TryParseEngine(names[i], out var expected);
            Assert.Equal(parsed, cached);
            Assert.Equal(expected, instance);
        }

        cache.EndPass(names.Length);
    }

    private static string Engine(int pid, int engine) =>
        string.Create(System.Globalization.CultureInfo.InvariantCulture,
            $"pid_{pid}_luid_0x00000000_0x0001b1d7_phys_0_eng_{engine}_engtype_3D");
}
