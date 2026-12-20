using Helm.Core.History;
using Helm.Core.Sensors;
using Helm.Core.Tests.Fakes;
using static Helm.Core.Tests.History.HistoryStoreCatalogTests;

namespace Helm.Core.Tests.History;

public sealed class HistoryStorePersistenceTests
{
    private static readonly TimeSpan OneSecond = TimeSpan.FromSeconds(1);

    [Fact]
    public void Reopening_the_file_restores_history_and_keeps_writing()
    {
        using var file = new TempHistoryFile();
        var time = new FakeTimeProvider();
        using (var h = new HistoryHarness(file.Path, time: time))
        {
            h.SetSensors("a", "b");
            h.SampleEverySecond(30, static i => i);
            Assert.Null(h.Store.Diagnostic);
            Assert.Equal(new FileInfo(file.Path).Length, h.Store.FileBytes);
        }

        // Restart 10 s later: the pause reads as a gap, both sides keep their values.
        time.AdvanceSeconds(10);
        using var reopened = new HistoryHarness(file.Path, time: time);
        reopened.SetSensors("b", "a");
        reopened.Sample(100, 200);

        var a = reopened.Read("a", HistoryHarness.Start, reopened.Now, OneSecond);
        var b = reopened.Read("b", HistoryHarness.Start, reopened.Now, OneSecond);

        Assert.Null(reopened.Store.Diagnostic);
        Assert.Equal(41, a.Length);
        Assert.All(a[..30], static (p, i) => Assert.Equal(i, p.Average));
        Assert.All(a[30..40], static p => Assert.True(p.IsGap));
        Assert.Equal(200, a[40].Average);
        Assert.Equal(100, b[40].Average);
        Assert.Equal(29, b[29].Average);
        Assert.False(File.Exists(file.BackupPath));
    }

    [Fact]
    public void The_file_has_a_fixed_size_and_never_grows()
    {
        using var file = new TempHistoryFile();
        using var h = new HistoryHarness(file.Path, SmallTiers, BytesFor(3));

        var initial = new FileInfo(file.Path).Length;
        for (var round = 0; round < 10; round++)
        {
            h.SetSensors($"a{round}", $"b{round}");
            h.SampleEverySecond(5, static i => i);
        }

        h.Store.Flush();

        Assert.Equal(BytesFor(3), initial);
        Assert.Equal(initial, h.Store.FileBytes);
        Assert.Equal(initial, new FileInfo(file.Path).Length);
    }

    [Fact]
    public void Eviction_order_survives_a_restart()
    {
        using var file = new TempHistoryFile();
        var time = new FakeTimeProvider();
        using (var h = new HistoryHarness(file.Path, SmallTiers, BytesFor(2), time))
        {
            // "recent" takes column 0, so a tie in the restored order would wrongly evict it.
            h.SetSensors("recent", "old");
            h.Sample(1, 1);
            h.Time.AdvanceSeconds(1);
            h.Sample(2, double.NaN);
        }

        time.AdvanceSeconds(1);
        using var reopened = new HistoryHarness(file.Path, SmallTiers, BytesFor(2), time);
        reopened.SetSensors("new");
        reopened.Sample(3);

        Assert.False(reopened.Store.Contains(new SensorId("old")));
        Assert.True(reopened.Store.Contains(new SensorId("recent")));
        Assert.True(reopened.Store.Contains(new SensorId("new")));
    }

    [Fact]
    public void A_corrupt_header_starts_a_fresh_file_and_keeps_the_old_one()
    {
        using var file = new TempHistoryFile();
        WriteHistory(file.Path);
        using (var stream = new FileStream(file.Path, FileMode.Open, FileAccess.Write))
        {
            stream.Write("GARBAGE!"u8);
        }

        using var h = new HistoryHarness(file.Path);

        AssertRecovered(h, file);
    }

    [Fact]
    public void A_corrupt_directory_starts_a_fresh_file()
    {
        using var file = new TempHistoryFile();
        WriteHistory(file.Path);
        using (var stream = new FileStream(file.Path, FileMode.Open, FileAccess.Write))
        {
            // Directory entry 0 claims an id longer than an entry can hold.
            stream.Position = 4096;
            stream.Write(BitConverter.GetBytes(9999));
        }

        using var h = new HistoryHarness(file.Path);

        AssertRecovered(h, file);
    }

    [Fact]
    public void A_truncated_file_starts_a_fresh_file()
    {
        using var file = new TempHistoryFile();
        WriteHistory(file.Path);
        using (var stream = new FileStream(file.Path, FileMode.Open, FileAccess.Write))
        {
            stream.SetLength(stream.Length / 2);
        }

        using var h = new HistoryHarness(file.Path);

        AssertRecovered(h, file);
    }

    [Fact]
    public void Different_tiers_start_a_fresh_file()
    {
        using var file = new TempHistoryFile();
        WriteHistory(file.Path);

        using var h = new HistoryHarness(file.Path, SmallTiers, BytesFor(4));

        AssertRecovered(h, file);
        Assert.Equal(BytesFor(4), new FileInfo(file.Path).Length);
    }

    [Fact]
    public void A_file_in_use_by_another_store_falls_back_to_memory()
    {
        using var file = new TempHistoryFile();
        using var first = new HistoryHarness(file.Path, SmallTiers, BytesFor(2));

        using var second = new HistoryHarness(file.Path, SmallTiers, BytesFor(2));
        second.SetSensors("s");
        second.Sample(4);

        Assert.Equal(0, second.Store.FileBytes);
        Assert.Contains("in memory only", second.Store.Diagnostic, StringComparison.Ordinal);
        Assert.Equal(4, Assert.Single(second.Read("s", HistoryHarness.Start, second.Now, OneSecond)).Average);
        Assert.Equal(BytesFor(2), first.Store.FileBytes);
    }

    [Fact]
    public void A_missing_folder_is_created()
    {
        using var file = new TempHistoryFile();
        var nested = Path.Combine(file.Folder, "a", "b", "history.bin");

        using var h = new HistoryHarness(nested, SmallTiers, BytesFor(1));

        Assert.True(File.Exists(nested));
        Assert.Null(h.Store.Diagnostic);
    }

    private static void WriteHistory(string path)
    {
        using var h = new HistoryHarness(path);
        h.SetSensors("s");
        h.SampleEverySecond(3, static i => i);
    }

    private static void AssertRecovered(HistoryHarness h, TempHistoryFile file)
    {
        Assert.Contains("was not usable", h.Store.Diagnostic, StringComparison.Ordinal);
        Assert.True(File.Exists(file.BackupPath));
        Assert.False(h.Store.Contains(new SensorId("s")));
        Assert.Equal(new FileInfo(file.Path).Length, h.Store.FileBytes);

        h.SetSensors("s");
        h.Sample(7);
        Assert.Equal(7, Assert.Single(h.Read("s", h.Now, h.Now, OneSecond)).Average);
    }
}
