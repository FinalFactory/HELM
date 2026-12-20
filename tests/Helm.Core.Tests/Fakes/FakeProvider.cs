using Helm.Core.Sensors;

namespace Helm.Core.Tests.Fakes;

internal delegate SampleStatus SampleCallback(FakeProvider provider, SensorWriter writer, in SampleContext context);

internal delegate void DiscoverCallback(FakeProvider provider, ISensorRegistrar registrar);

/// <summary>
/// Scriptable provider. By default it declares <see cref="Components"/> and <see cref="Sensors"/> and writes
/// <see cref="Values"/> (NaN entries are skipped, so they stay unwritten). Everything it sees is recorded.
/// </summary>
internal sealed class FakeProvider : ISensorProvider
{
    public FakeProvider(string name, params SensorInfo[] sensors)
    {
        Name = name;
        Sensors = [.. sensors];
        Values = new double[sensors.Length];
        Values.AsSpan().Fill(double.NaN);
    }

    public string Name { get; }

    public TimeSpan MinimumInterval { get; set; }

    public List<ComponentInfo> Components { get; } = [];

    /// <summary>Sensors declared by the next <see cref="Discover"/>.</summary>
    public List<SensorInfo> Sensors { get; set; }

    public SensorHandle[] Handles { get; private set; } = [];

    /// <summary>The sensors of the last discovery, matching <see cref="Handles"/>.</summary>
    public SensorInfo[] Declared { get; private set; } = [];

    /// <summary>When set, the default sample writes this per declared sensor instead of <see cref="Values"/>.</summary>
    public Func<SensorInfo, double>? ValueOf { get; set; }

    /// <summary>Values written by the default sample, by declaration order. NaN = not written.</summary>
    public double[] Values { get; set; }

    /// <summary>Statuses returned by the next samples, before falling back to <see cref="Status"/>.</summary>
    public Queue<SampleStatus> StatusQueue { get; } = new();

    public SampleStatus Status { get; set; } = SampleStatus.Ok;

    public Exception? SampleException { get; set; }

    public Exception? DiscoverException { get; set; }

    public Exception? DisposeException { get; set; }

    public SampleCallback? OnSample { get; set; }

    public DiscoverCallback? OnDiscover { get; set; }

    public bool RecordContexts { get; set; } = true;

    public List<SampleContext> Contexts { get; } = [];

    public ISensorRegistrar? LastRegistrar { get; private set; }

    public int DiscoverCount { get; private set; }

    public int SampleCount { get; private set; }

    public int DisposeCount { get; private set; }

    public SampleContext LastContext => Contexts[^1];

    public void Discover(ISensorRegistrar registrar)
    {
        DiscoverCount++;
        LastRegistrar = registrar;
        if (DiscoverException is not null)
        {
            throw DiscoverException;
        }

        foreach (var component in Components)
        {
            registrar.AddComponent(component);
        }

        var handles = new SensorHandle[Sensors.Count];
        for (var i = 0; i < Sensors.Count; i++)
        {
            handles[i] = registrar.AddSensor(Sensors[i]);
        }

        Handles = handles;
        Declared = [.. Sensors];
        if (Values.Length != handles.Length)
        {
            var values = new double[handles.Length];
            values.AsSpan().Fill(double.NaN);
            Values.AsSpan(0, Math.Min(Values.Length, values.Length)).CopyTo(values);
            Values = values;
        }

        OnDiscover?.Invoke(this, registrar);
    }

    public SampleStatus Sample(SensorWriter writer, in SampleContext context)
    {
        SampleCount++;
        if (RecordContexts)
        {
            Contexts.Add(context);
        }

        if (SampleException is not null)
        {
            throw SampleException;
        }

        if (OnSample is not null)
        {
            return OnSample(this, writer, in context);
        }

        if (ValueOf is not null)
        {
            for (var i = 0; i < Handles.Length; i++)
            {
                writer.Set(Handles[i], ValueOf(Declared[i]));
            }

            return StatusQueue.Count > 0 ? StatusQueue.Dequeue() : Status;
        }

        for (var i = 0; i < Handles.Length && i < Values.Length; i++)
        {
            if (!double.IsNaN(Values[i]))
            {
                writer.Set(Handles[i], Values[i]);
            }
        }

        return StatusQueue.Count > 0 ? StatusQueue.Dequeue() : Status;
    }

    public void Dispose()
    {
        DisposeCount++;
        if (DisposeException is not null)
        {
            throw DisposeException;
        }
    }
}

/// <summary>Short-hands for declaring test sensors.</summary>
internal static class TestSensors
{
    public static SensorInfo Info(string component, string key, SensorKind kind = SensorKind.Utilization,
        SensorRole role = SensorRole.None, SensorCost cost = SensorCost.Low, string? name = null) =>
        new(new ComponentId(component), key, name ?? key, kind, role, cost);

    public static SensorInfo High(string component, string key) =>
        Info(component, key, cost: SensorCost.High);

    public static SensorId Id(string value) => new(value);

    public static SensorSampler CreateSampler(FakeTimeProvider time, params ISensorProvider[] providers) =>
        new(providers, null, time);

    public static SensorSampler CreateSampler(FakeTimeProvider time, SensorSamplerOptions options,
        params ISensorProvider[] providers) => new(providers, options, time);
}
