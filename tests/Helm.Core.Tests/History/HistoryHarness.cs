using Helm.Core.History;
using Helm.Core.Sensors;
using Helm.Core.Tests.Fakes;

namespace Helm.Core.Tests.History;

/// <summary>
/// Drives a <see cref="HistoryStore"/> with hand-built catalogs and frames on a fake clock, so tests control exactly
/// which bucket every sample lands in. <see cref="FakeTimeProvider.Epoch"/> is aligned to 2 minutes, so all default
/// tiers start a bucket there.
/// </summary>
internal sealed class HistoryHarness : IDisposable
{
    private int _version;
    private long _sequence;

    public HistoryHarness(string? path = null, IReadOnlyList<HistoryTier>? tiers = null, long maxFileBytes = 0,
        FakeTimeProvider? time = null)
    {
        Time = time ?? new FakeTimeProvider();
        Options = new HistoryStoreOptions
        {
            FilePath = path,
            Tiers = tiers ?? HistoryStoreOptions.DefaultTiers,
            MaxFileBytes = maxFileBytes > 0 ? maxFileBytes : HistoryStoreOptions.DefaultMaxFileBytes,
            TimeProvider = Time,
        };
        Store = new HistoryStore(Options);
    }

    public FakeTimeProvider Time { get; }

    public HistoryStoreOptions Options { get; }

    public HistoryStore Store { get; }

    public SensorCatalog Catalog { get; private set; } = SensorCatalog.Empty;

    public static DateTimeOffset Start => FakeTimeProvider.Epoch;

    public DateTimeOffset Now => Time.GetUtcNow();

    /// <summary>Replaces the catalog, as a topology change would.</summary>
    public void SetSensors(params string[] ids) => Catalog = CreateCatalog(++_version, ids);

    /// <summary>One frame at the current fake time; values in catalog order.</summary>
    public void Sample(params double[] values) =>
        Store.OnSample(new SampleFrame(Catalog, values, Time.GetTimestamp(), Time.GetUtcNow(), ++_sequence));

    /// <summary>
    /// Samples once per second for <paramref name="seconds"/> seconds; every sensor gets <paramref name="valueAt"/>
    /// of the second's index.
    /// </summary>
    public void SampleEverySecond(int seconds, Func<int, double> valueAt)
    {
        var values = new double[Catalog.Sensors.Count];
        for (var i = 0; i < seconds; i++)
        {
            Array.Fill(values, valueAt(i));
            Sample(values);
            Time.AdvanceSeconds(1);
        }
    }

    public HistoryPoint[] Read(string id, DateTimeOffset oldest, DateTimeOffset newest, TimeSpan resolution,
        int capacity = 8192)
    {
        var buffer = new HistoryPoint[capacity];
        var count = Store.Read(new SensorId(id), oldest, newest, resolution, buffer);
        return buffer[..count];
    }

    public static SensorCatalog CreateCatalog(int version, params string[] ids) => new(version,
        [.. ids.Select(static (id, index) => new SensorDescriptor(new SensorId(id), index,
            new SensorInfo(new ComponentId("test"), id, id, SensorKind.Utilization), "test"))], []);

    public void Dispose() => Store.Dispose();
}

/// <summary>A temporary file path, deleted with its backups at the end of the test.</summary>
internal sealed class TempHistoryFile : IDisposable
{
    public TempHistoryFile()
    {
        Folder = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "helm-history-tests",
            Guid.NewGuid().ToString("N"));
        Path = System.IO.Path.Combine(Folder, "history.bin");
    }

    public string Folder { get; }

    public string Path { get; }

    public string BackupPath => Path + ".bak";

    public void Dispose()
    {
        try
        {
            Directory.Delete(Folder, recursive: true);
        }
        catch (DirectoryNotFoundException)
        {
        }
    }
}
