using System.Diagnostics;
using Helm.Core.Processes;
using Helm.Platform.Linux.Gpu;
using Helm.Platform.Linux.Processes;
using Helm.Platform.Linux.Tests.Processes;

namespace Helm.Platform.Linux.Tests.Gpu;

/// <summary>
/// Per-process GPU use against the captured process tree plus descriptor tables written as files (the portable path
/// reads a regular file in <c>fd/</c> as a link whose target is its text).
/// </summary>
public sealed class LinuxProcessGpuSourceTests
{
    private const long Start = 1_000_000;

    [Fact]
    public void Busiest_engine_of_the_busiest_gpu_with_memory_per_process()
    {
        using var tree = ProcessFixture.CopyOfCaptured();
        var amd = Text("amdgpu-6.8.txt");
        var xe = Text("xe.txt");
        // bash (1): an amdgpu client open twice (dup: same client id, counted once).
        tree.Write("proc/1/fd/3", "/dev/dri/renderD128");
        tree.Write("proc/1/fd/4", "/dev/dri/renderD128");
        tree.Write("proc/1/fd/5", "socket:[123]");
        tree.Write("proc/1/fdinfo/3", amd);
        tree.Write("proc/1/fdinfo/4", amd);
        // 8: an xe client.
        tree.Write("proc/8/fd/5", "/dev/dri/card1");
        tree.Write("proc/8/fdinfo/5", xe);
        // 10: no GPU at all; 12: NVIDIA's proprietary device (no DRM statistics); 15: an empty table; 11: no fd
        // directory (not readable).
        tree.Write("proc/10/fd/0", "/dev/null");
        tree.Write("proc/12/fd/3", "/dev/nvidia0");
        Directory.CreateDirectory(tree.PathOf("proc/15/fd"));
        var now = Start;
        using var index = CreateIndex(tree, () => now);
        using var source = new LinuxProcessGpuSource(index, () => now);
        var metrics = new Dictionary<int, ProcessMetrics>();

        Assert.Equal(ProcessFields.Gpu, source.Fields);
        Assert.True(source.Read(metrics));

        // First sample: memory is known, utilization needs a second one.
        Assert.Equal([1, 8, 10, 15], metrics.Keys.Order());
        Assert.True(double.IsNaN(metrics[1].GpuPercent));
        Assert.Equal(524288UL * 1024, metrics[1].GpuDedicatedBytes);
        Assert.Equal(8192UL * 1024, metrics[1].GpuSharedBytes);
        Assert.Equal(23992UL * 1024, metrics[8].GpuDedicatedBytes);
        Assert.Equal(0, metrics[10].GpuPercent);
        Assert.Null(metrics[10].GpuEngine);
        Assert.Equal(0UL, metrics[10].GpuDedicatedBytes);
        Assert.Equal(0, metrics[15].GpuPercent);

        // One second later: gfx +0.5 s (50 %), dec +0.1 s (10 %), a first use of compute +0.2 s (20 %).
        now += Stopwatch.Frequency;
        amd = amd.Replace("drm-engine-gfx:\t2000000000 ns", "drm-engine-gfx:\t2500000000 ns", StringComparison.Ordinal)
            .Replace("drm-engine-dec:\t500000000 ns", "drm-engine-dec:\t600000000 ns\ndrm-engine-compute:\t200000000 ns",
                StringComparison.Ordinal);
        tree.Write("proc/1/fdinfo/3", amd);
        tree.Write("proc/1/fdinfo/4", amd);
        // xe: rcs 10 % of the cycles; vcs (capacity 2) 80 % of its cycles summed over two engines = 40 %.
        xe = xe.Replace("drm-cycles-rcs:\t28257900", "drm-cycles-rcs:\t35912900", StringComparison.Ordinal)
            .Replace("drm-cycles-vcs:\t0", "drm-cycles-vcs:\t61241600", StringComparison.Ordinal)
            .Replace("\t7655183225", "\t7731735225", StringComparison.Ordinal);
        tree.Write("proc/8/fdinfo/5", xe);
        Assert.True(source.Read(metrics));

        Assert.Equal(50, metrics[1].GpuPercent, 6);
        Assert.Equal("3D", metrics[1].GpuEngine);
        Assert.Equal(40, metrics[8].GpuPercent, 6);
        Assert.Equal("VideoDecode", metrics[8].GpuEngine);
        Assert.Equal(0, metrics[10].GpuPercent);
    }

    [Fact]
    public void A_client_shared_with_another_process_counts_once_and_idle_clients_are_zero()
    {
        using var tree = ProcessFixture.CopyOfCaptured();
        var amd = Text("amdgpu-6.8.txt");
        // The same client (passed with SCM_RIGHTS) in 1 and 8; 10 has its own idle client (no engine lines).
        tree.Write("proc/1/fd/3", "/dev/dri/renderD128");
        tree.Write("proc/1/fdinfo/3", amd);
        tree.Write("proc/8/fd/3", "/dev/dri/renderD128");
        tree.Write("proc/8/fdinfo/3", amd);
        tree.Write("proc/10/fd/3", "/dev/dri/renderD128");
        tree.Write("proc/10/fdinfo/3", "drm-driver:\tamdgpu\ndrm-client-id:\t99\ndrm-pdev:\t0000:03:00.0\n");
        var now = Start;
        using var index = CreateIndex(tree, () => now);
        using var source = new LinuxProcessGpuSource(index, () => now);
        var metrics = new Dictionary<int, ProcessMetrics>();
        Assert.True(source.Read(metrics));
        now += Stopwatch.Frequency;
        Assert.True(source.Read(metrics));

        // Process 1 is listed first: it gets the client; 8 holds a descriptor of it but no usage of its own.
        Assert.Equal(524288UL * 1024, metrics[1].GpuDedicatedBytes);
        Assert.Equal(0, metrics[1].GpuPercent);
        Assert.Equal(0, metrics[8].GpuPercent);
        Assert.Equal(0UL, metrics[8].GpuDedicatedBytes);
        Assert.Equal(0, metrics[10].GpuPercent);
        Assert.Null(metrics[10].GpuEngine);
    }

    [Fact]
    public void Gpu_descriptors_of_drivers_without_statistics_are_unknown()
    {
        using var tree = ProcessFixture.CopyOfCaptured();
        tree.Write("proc/1/fd/3", "/dev/dri/card0");
        tree.Write("proc/1/fdinfo/3", Text("nouveau.txt"));
        tree.Write("proc/8/fd/3", "/dev/dri/renderD128");
        using var index = CreateIndex(tree, () => Start);
        using var source = new LinuxProcessGpuSource(index, () => Start);
        var metrics = new Dictionary<int, ProcessMetrics>();

        Assert.True(source.Read(metrics));

        // nouveau writes no DRM keys; 8's fdinfo is missing (closed since the scan).
        Assert.DoesNotContain(1, metrics.Keys);
        Assert.DoesNotContain(8, metrics.Keys);
    }

    [Fact]
    public void A_process_that_opens_the_gpu_later_is_noticed_when_its_table_changes()
    {
        using var tree = ProcessFixture.CopyOfCaptured();
        tree.Write("proc/10/fd/0", "/dev/null");
        var now = Start;
        using var index = CreateIndex(tree, () => now);
        using var source = new LinuxProcessGpuSource(index, () => now);
        var metrics = new Dictionary<int, ProcessMetrics>();
        Assert.True(source.Read(metrics));
        Assert.Equal(0UL, metrics[10].GpuDedicatedBytes);

        tree.Write("proc/10/fd/7", "/dev/dri/renderD128");
        tree.Write("proc/10/fdinfo/7", Text("amdgpu-6.12.txt"));

        // Within the change-check interval nothing is reread; after it the grown table is.
        now += Stopwatch.Frequency;
        Assert.True(source.Read(metrics));
        Assert.Equal(0UL, metrics[10].GpuDedicatedBytes);
        now += (long)(ProcessDescriptorIndex.ChangeCheckInterval.TotalSeconds * Stopwatch.Frequency);
        Assert.True(source.Read(metrics));
        Assert.Equal(256UL << 20, metrics[10].GpuDedicatedBytes);

        // A table that changed without changing its size is reread after the maximum age.
        tree.Write("proc/10/fd/7", "/dev/null");
        now += 2 * (long)(ProcessDescriptorIndex.ChangeCheckInterval.TotalSeconds * Stopwatch.Frequency);
        Assert.True(source.Read(metrics));
        Assert.Equal(256UL << 20, metrics[10].GpuDedicatedBytes);
        now += (long)(ProcessDescriptorIndex.MaximumAge.TotalSeconds * Stopwatch.Frequency);
        Assert.True(source.Read(metrics));
        Assert.Equal(0UL, metrics[10].GpuDedicatedBytes);
    }

    [Theory]
    [InlineData("/dev/dri/renderD128", true)]
    [InlineData("/dev/dri/card0", true)]
    [InlineData("/dev/dri/card12", true)]
    [InlineData("/dev/dri/by-path/pci-0000:03:00.0-render", false)]
    [InlineData("/dev/dri/cardX", false)]
    [InlineData("/dev/dri/card", false)]
    [InlineData("/dev/nvidia0", false)]
    [InlineData("socket:[1]", false)]
    public void Drm_device_links_are_recognized(string target, bool expected) =>
        Assert.Equal(expected, DescriptorTarget.IsDrmDevice(System.Text.Encoding.UTF8.GetBytes(target)));

    internal static ProcessDescriptorIndex CreateIndex(ProcessFixture tree, Func<long> clock, uint userId = 0)
    {
        var index = ProcessDescriptorIndex.TryCreate(tree.Options, userId, allowNative: false, clock);
        Assert.NotNull(index);
        return index;
    }

    private static string Text(string name) => System.Text.Encoding.UTF8.GetString(DrmFdInfoParserTests.Fixture(name));
}
