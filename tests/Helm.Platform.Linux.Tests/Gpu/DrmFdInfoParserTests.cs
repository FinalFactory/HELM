using System.Text;
using Helm.Platform.Linux.Gpu;

namespace Helm.Platform.Linux.Tests.Gpu;

public sealed class DrmFdInfoParserTests
{
    [Fact]
    public void Amdgpu_before_6_11_gives_legacy_memory_and_only_used_engines()
    {
        var (names, usage) = Parse("amdgpu-6.8.txt");

        Assert.True(usage.IsDrmClient);
        Assert.Equal("0000:03:00.0", names.DeviceName(usage.Device));
        Assert.True(usage.HasClientId);
        Assert.Equal(36UL, usage.ClientId);
        Assert.Equal(["gfx", "dma", "dec"], Engines(names, usage));
        Assert.Equal(2_000_000_000UL, Busy(names, usage, "gfx"));
        Assert.Equal(DrmEngineCounter.Nanoseconds, usage.Counters[0]);
        Assert.Equal(1u, usage.Capacity[0]);
        Assert.Equal(524288UL * 1024, usage.MemoryBytes(names, DrmRegionKind.Dedicated));
        Assert.Equal(8192UL * 1024, usage.MemoryBytes(names, DrmRegionKind.Shared));
    }

    [Fact]
    public void Amdgpu_6_11_prefers_resident_over_total_memory()
    {
        var (names, usage) = Parse("amdgpu-6.12.txt");

        // resident 256 MiB, not total 300 MiB (44 MiB evicted to system memory) or shared 12 MiB.
        Assert.Equal(256UL << 20, usage.MemoryBytes(names, DrmRegionKind.Dedicated));
        Assert.Equal(2UL << 20, usage.MemoryBytes(names, DrmRegionKind.Shared));
        Assert.Equal(["gfx", "compute", "enc"], Engines(names, usage));
        Assert.Equal(12UL, usage.ClientId);
    }

    [Fact]
    public void I915_reads_capacity_and_system_memory_as_shared()
    {
        var (names, usage) = Parse("i915.txt");

        Assert.Equal("0000:00:02.0", names.DeviceName(usage.Device));
        Assert.Equal(["render", "copy", "video", "video-enhance"], Engines(names, usage));
        Assert.Equal(9288864723UL, Busy(names, usage, "render"));
        Assert.Equal(2u, usage.Capacity[Slot(names, usage, "video")]);
        Assert.Equal(1u, usage.Capacity[Slot(names, usage, "copy")]);
        Assert.Equal(0UL, usage.MemoryBytes(names, DrmRegionKind.Dedicated));
        // system0 12 MiB is shared; stolen-system0 is not counted.
        Assert.Equal(12UL << 20, usage.MemoryBytes(names, DrmRegionKind.Shared));
    }

    [Fact]
    public void Xe_reads_cycles_with_their_totals()
    {
        var (names, usage) = Parse("xe.txt");

        Assert.Equal(["rcs", "bcs", "vcs", "vecs", "ccs"], Engines(names, usage));
        var rcs = Slot(names, usage, "rcs");
        Assert.Equal(DrmEngineCounter.Cycles, usage.Counters[rcs]);
        Assert.Equal(28257900UL, usage.Busy[rcs]);
        Assert.Equal(7655183225UL, usage.TotalCycles[rcs]);
        Assert.Equal(2u, usage.Capacity[Slot(names, usage, "vcs")]);
        Assert.Equal(23992UL * 1024, usage.MemoryBytes(names, DrmRegionKind.Dedicated));
        Assert.Equal(192UL * 1024, usage.MemoryBytes(names, DrmRegionKind.Shared));
    }

    [Theory]
    [InlineData("nouveau.txt")]
    [InlineData("eventfd.txt")]
    public void Files_without_drm_driver_are_not_drm_clients(string file)
    {
        var names = new DrmNameTable();
        var usage = new DrmClientUsage();

        Assert.False(DrmFdInfoParser.TryParse(Fixture(file), names, usage));
        Assert.False(usage.IsDrmClient);
        Assert.Equal(0, usage.EngineCount);
    }

    [Fact]
    public void Platform_gpu_without_pdev_is_keyed_by_driver_and_bad_values_are_ignored()
    {
        var names = new DrmNameTable();
        var usage = new DrmClientUsage();
        var content = "drm-driver:\tpanfrost\ndrm-client-id:\tx\ndrm-engine-fragment:\t100 ns\n" +
            "drm-engine-vertex-tiler:\t12\ndrm-engine-capacity-fragment:\t0\ndrm-memory-vram:\t5 GiB\n";

        Assert.True(DrmFdInfoParser.TryParse(Encoding.UTF8.GetBytes(content), names, usage));

        Assert.Equal("panfrost", names.DeviceName(usage.Device));
        Assert.False(usage.HasClientId);
        // "12" without the ns unit and capacity 0 are rejected; GiB is not a unit the document allows.
        Assert.Equal(["fragment"], Engines(names, usage));
        Assert.Equal(1u, usage.Capacity[0]);
        Assert.Equal(0, usage.RegionCount);
    }

    [Theory]
    [InlineData("4096", 4096UL)]
    [InlineData("8 KiB", 8192UL)]
    [InlineData("3 MiB", 3UL << 20)]
    public void Memory_values_have_optional_units(string text, ulong expected)
    {
        Assert.True(DrmFdInfoParser.TryParseMemory(Encoding.UTF8.GetBytes(text), out var bytes));
        Assert.Equal(expected, bytes);
    }

    [Theory]
    [InlineData("")]
    [InlineData("x KiB")]
    [InlineData("1 kB")]
    [InlineData("1 KiB extra")]
    [InlineData("18446744073709551615 KiB")]
    public void Bad_memory_values_are_rejected(string text) =>
        Assert.False(DrmFdInfoParser.TryParseMemory(Encoding.UTF8.GetBytes(text), out _));

    [Theory]
    [InlineData("gfx", "3D")]
    [InlineData("render", "3D")]
    [InlineData("rcs", "3D")]
    [InlineData("compute", "Compute")]
    [InlineData("ccs", "Compute")]
    [InlineData("dma", "Copy")]
    [InlineData("copy", "Copy")]
    [InlineData("bcs", "Copy")]
    [InlineData("dec", "VideoDecode")]
    [InlineData("video", "VideoDecode")]
    [InlineData("vcs", "VideoDecode")]
    [InlineData("enc", "VideoEncode")]
    [InlineData("enc_1", "VideoEncode")]
    [InlineData("video-enhance", "VideoProcessing")]
    [InlineData("vecs", "VideoProcessing")]
    [InlineData("jpeg", "JPEG")]
    [InlineData("fragment", "fragment")]
    public void Engine_names_map_to_task_manager_types(string engine, string expected) =>
        Assert.Equal(expected, DrmNameTable.DisplayName(Encoding.UTF8.GetBytes(engine)));

    [Fact]
    public void Reparsing_reuses_names_and_does_not_allocate()
    {
        var names = new DrmNameTable();
        var usage = new DrmClientUsage();
        var content = Fixture("xe.txt");
        Assert.True(DrmFdInfoParser.TryParse(content, names, usage));

        var allocated = Sources.Allocations.Measure(() => DrmFdInfoParser.TryParse(content, names, usage));

        Assert.Equal(0, allocated);
        Assert.Equal(5, names.EngineCount);
        Assert.Equal(1, names.DeviceCount);
    }

    internal static byte[] Fixture(string name) =>
        File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "gpu", name));

    private static (DrmNameTable Names, DrmClientUsage Usage) Parse(string file)
    {
        var names = new DrmNameTable();
        var usage = new DrmClientUsage();
        Assert.True(DrmFdInfoParser.TryParse(Fixture(file), names, usage));
        return (names, usage);
    }

    private static string[] Engines(DrmNameTable names, DrmClientUsage usage) =>
        [.. usage.Engines.Take(usage.EngineCount).Select(names.EngineName)];

    private static int Slot(DrmNameTable names, DrmClientUsage usage, string engine) =>
        Array.IndexOf(Engines(names, usage), engine);

    private static ulong Busy(DrmNameTable names, DrmClientUsage usage, string engine) =>
        usage.Busy[Slot(names, usage, engine)];
}
