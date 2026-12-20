using System.Text;
using Helm.Platform.Linux.IO;
using Microsoft.Win32.SafeHandles;

namespace Helm.Platform.Linux.Tests.Sources;

public sealed class SysFileTests
{
    [Fact]
    public void A_failed_read_fails_only_that_read_and_the_next_starts_at_offset_zero_again()
    {
        // An I2C device that does not answer once: the sysfs show() callback returns ENXIO for one read. The runtime's
        // RandomAccess.Read switches the handle to read(2) for good after ENXIO, which then returns nothing forever.
        using var tree = FixtureTree.Empty().Write("sys/class/hwmon/hwmon6/temp1_input", "36500\n");
        var kernel = new FlakyAttribute("36500\n"u8.ToArray()) { FailuresLeft = 1 };
        using var file = SysFile.TryOpen(tree.PathOf("sys/class/hwmon/hwmon6/temp1_input"), 64, kernel.Read);
        Assert.NotNull(file);

        Assert.False(file.TryReadInt64(out _));
        for (var i = 0; i < 3; i++)
        {
            Assert.True(file.TryReadInt64(out var value));
            Assert.Equal(36500, value);
        }

        Assert.All(kernel.Offsets, offset => Assert.True(offset is 0 or 6));
        Assert.Equal(7, kernel.Offsets.Count); // the failed read, then (0, then 6 for end of file) three times
    }

    [Fact]
    public void Content_larger_than_the_buffer_is_read_completely()
    {
        var text = string.Concat(Enumerable.Repeat("cpu0 1 2 3 4 5 6 7 8 9 10\n", 40));
        using var tree = FixtureTree.Empty().Write("proc/stat", text);
        using var file = SysFile.TryOpen(tree.PathOf("proc/stat"), 64);
        Assert.NotNull(file);

        Assert.True(file.TryRead(out var first));
        Assert.Equal(text, Encoding.ASCII.GetString(first));
        Assert.True(file.TryRead(out var second));
        Assert.Equal(text, Encoding.ASCII.GetString(second));
    }

    [LinuxFact]
    public void Linux_reads_go_through_pread_and_see_every_update()
    {
        Assert.Equal(Environment.Is64BitProcess, SysFile.UsesLibcPread);
        using var tree = FixtureTree.Empty().Write("sys/class/hwmon/hwmon0/temp1_input", "40000\n");
        using var file = SysFile.TryOpen(tree.PathOf("sys/class/hwmon/hwmon0/temp1_input"), 64);
        Assert.NotNull(file);

        for (var value = 40000; value < 40010; value++)
        {
            tree.Write("sys/class/hwmon/hwmon0/temp1_input",
                value.ToString(System.Globalization.CultureInfo.InvariantCulture) + "\n");
            Assert.True(file.TryReadInt64(out var read));
            Assert.Equal(value, read);
        }

        Assert.Equal(0, Allocations.Measure(() => file.TryReadInt64(out _)));
        Assert.True(SysFile.UsesLibcPread || !Environment.Is64BitProcess);
    }

    [LinuxFact]
    public void Live_procfs_files_read_repeatedly()
    {
        using var file = SysFile.TryOpen("/proc/stat");
        Assert.NotNull(file);
        Assert.True(file.TryRead(out var first));
        Assert.StartsWith("cpu ", Encoding.ASCII.GetString(first), StringComparison.Ordinal);
        Assert.True(file.TryRead(out var second));
        Assert.StartsWith("cpu ", Encoding.ASCII.GetString(second), StringComparison.Ordinal);
    }

    /// <summary>A sysfs attribute whose driver fails a number of reads, then answers like pread on its content.</summary>
    private sealed class FlakyAttribute(byte[] content)
    {
        public int FailuresLeft { get; set; }

        public List<long> Offsets { get; } = [];

        public int Read(SafeFileHandle handle, Span<byte> buffer, long offset)
        {
            Offsets.Add(offset);
            if (FailuresLeft > 0)
            {
                FailuresLeft--;
                return -1;
            }

            if (offset >= content.Length)
            {
                return 0;
            }

            var count = Math.Min(buffer.Length, content.Length - (int)offset);
            content.AsSpan((int)offset, count).CopyTo(buffer);
            return count;
        }
    }
}
