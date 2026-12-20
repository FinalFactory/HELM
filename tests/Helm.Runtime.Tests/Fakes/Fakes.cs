using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Helm.Core.Platform;
using Helm.Core.Processes;
using Helm.Core.Sensors;

namespace Helm.Runtime.Tests.Fakes;

/// <summary>
/// Provider with one component and a few utilization sensors whose values the test sets. Thread-safe enough for the
/// engine thread: values are read with <see cref="Volatile"/>.
/// </summary>
internal sealed class FakeProvider : ISensorProvider
{
    private readonly double[] _values;
    private SensorHandle[] _handles = [];
    private int _disposeCount;

    public FakeProvider(string name, string component, params string[] keys)
    {
        Name = name;
        Component = new ComponentId(component);
        Keys = keys;
        Roles = new SensorRole[keys.Length];
        _values = new double[keys.Length];
    }

    public string Name { get; }

    public ComponentId Component { get; }

    public string[] Keys { get; }

    /// <summary>Role per key; set before the first discovery.</summary>
    public SensorRole[] Roles { get; }

    public TimeSpan MinimumInterval => TimeSpan.Zero;

    public int SampleCount => Volatile.Read(ref _sampleCount);

    public int DisposeCount => Volatile.Read(ref _disposeCount);

    private int _sampleCount;

    public SensorId IdOf(int index) => SensorId.Create(Component, Keys[index]);

    public void Set(int index, double value) => Volatile.Write(ref _values[index], value);

    public void Discover(ISensorRegistrar registrar)
    {
        registrar.AddComponent(new ComponentInfo(Component, ComponentKind.Other, Name));
        _handles = new SensorHandle[Keys.Length];
        for (var i = 0; i < Keys.Length; i++)
        {
            _handles[i] = registrar.AddSensor(new SensorInfo(Component, Keys[i], Keys[i], SensorKind.Utilization,
                Roles[i]));
        }
    }

    public SampleStatus Sample(SensorWriter writer, in SampleContext context)
    {
        Interlocked.Increment(ref _sampleCount);
        for (var i = 0; i < _handles.Length; i++)
        {
            writer.Set(_handles[i], Volatile.Read(ref _values[i]));
        }

        return SampleStatus.Ok;
    }

    public void Dispose() => Interlocked.Increment(ref _disposeCount);
}

/// <summary>A backend whose registrations the test writes.</summary>
internal sealed class FakeBackend(Action<PlatformBuilder> configure, string name = "fake") : IPlatformBackend
{
    public string Name => name;

    public void Configure(PlatformBuilder builder) => configure(builder);

    public PlatformServices Build() => PlatformBuilder.Build(this);
}

/// <summary>A feature that records its disposal.</summary>
internal sealed class DisposableHostInfo : IHostInfo, IDisposable
{
    public string HostName => "test-host";
    public string OsName => "TestOS";
    public string OsVersion => "1.0";
    public DateTimeOffset? BootTime => null;
    public int DisposeCount { get; private set; }
    public void Dispose() => DisposeCount++;
}

/// <summary>Reports a fixed set of processes whose CPU time grows on every read.</summary>
internal sealed class FakeProcessSource : IProcessSource
{
    private int _reads;

    public ProcessFields SupportedFields => ProcessFields.ParentProcessId | ProcessFields.StartTime |
        ProcessFields.CpuTime | ProcessFields.WorkingSet | ProcessFields.ThreadCount;

    public int Reads => Volatile.Read(ref _reads);

    public bool Read(List<ProcessCounters> processes)
    {
        var reads = Interlocked.Increment(ref _reads);
        processes.Clear();
        for (var pid = 100; pid < 103; pid++)
        {
            processes.Add(new ProcessCounters
            {
                ProcessId = pid,
                ParentProcessId = 1,
                StartTimeTicks = 1000 + pid,
                CpuTimeTicks = (ulong)(reads * 10_000 * (pid - 99)),
                WorkingSetBytes = 1UL << 20,
                ThreadCount = 2,
            });
        }

        return true;
    }

    public bool TryGetDetails(int processId, long startTimeTicks, [MaybeNullWhen(false)] out ProcessDetails details)
    {
        details = new ProcessDetails("proc" + processId.ToString(CultureInfo.InvariantCulture), null, null, null);
        return true;
    }
}

/// <summary>
/// Deterministic clock. Time only moves when a test says so; the timestamp starts far from zero so code that assumes
/// "timestamp 0 = start" is caught.
/// </summary>
internal sealed class FakeTimeProvider : TimeProvider
{
    public static readonly DateTimeOffset Epoch = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);

    private const long Origin = 1_000 * TimeSpan.TicksPerSecond;
    private long _timestamp = Origin;

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override long GetTimestamp() => Volatile.Read(ref _timestamp);

    public override DateTimeOffset GetUtcNow() => Epoch + TimeSpan.FromTicks(GetTimestamp() - Origin);

    public void Advance(TimeSpan delta) => Interlocked.Add(ref _timestamp, delta.Ticks);

    public void AdvanceSeconds(double seconds) => Advance(TimeSpan.FromSeconds(seconds));
}

internal static class Wait
{
    /// <summary>Polls until the condition holds; fails the test after the timeout.</summary>
    public static void Until(Func<bool> condition, string what, int timeoutMilliseconds = 10_000)
    {
        var deadline = Environment.TickCount64 + timeoutMilliseconds;
        while (!condition())
        {
            if (Environment.TickCount64 > deadline)
            {
                Assert.Fail("Timed out waiting for " + what + ".");
            }

            Thread.Sleep(20);
        }
    }
}

/// <summary>A temporary directory deleted with the test.</summary>
internal sealed class TempDirectory : IDisposable
{
    public TempDirectory()
    {
        Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "helm-runtime-tests",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path);
    }

    public string Path { get; }

    public string File(string name) => System.IO.Path.Combine(Path, name);

    public void Dispose()
    {
        try
        {
            Directory.Delete(Path, recursive: true);
        }
        catch (IOException)
        {
            // A watcher or memory map may still hold a handle for a moment; the OS cleans the temp folder.
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
