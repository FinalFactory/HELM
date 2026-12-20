using Helm.Core.Sensors;

namespace Helm.Platform.Windows.Tests.Providers;

/// <summary>Drives one provider through the real sampler, as the engine would.</summary>
internal sealed class ProviderHarness : IDisposable
{
    public ProviderHarness(ISensorProvider provider)
    {
        Sampler = new SensorSampler([provider]);
        Sampler.AddSink(Store);
    }

    public SensorSampler Sampler { get; }

    public SensorSnapshotStore Store { get; } = new();

    /// <summary>
    /// Samples <paramref name="count"/> times with <paramref name="delay"/> in between. More than two samples let a
    /// provider settle after a topology change (which costs one priming sample).
    /// </summary>
    public SensorSnapshot Run(int count, TimeSpan delay)
    {
        for (var i = 0; i < count; i++)
        {
            if (i > 0)
            {
                Thread.Sleep(delay);
            }

            Sampler.SampleOnce();
        }

        return Store.Capture();
    }

    public ProviderStatus Status => Sampler.GetProviderStatuses()[0];

    /// <summary>Managed bytes allocated by <paramref name="count"/> warm samples on this thread.</summary>
    public long MeasureAllocations(int count, TimeSpan delay)
    {
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < count; i++)
        {
            Thread.Sleep(delay);
            Sampler.SampleOnce();
        }

        return GC.GetAllocatedBytesForCurrentThread() - before;
    }

    public void Dispose() => Sampler.Dispose();
}
