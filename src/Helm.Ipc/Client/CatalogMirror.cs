using Helm.Core.Sensors;
using Helm.Ipc.Protocol;

namespace Helm.Ipc.Client;

/// <summary>
/// The collector's catalog and latest values, rebuilt locally as real <see cref="SensorCatalog"/> and
/// <see cref="SensorSnapshot"/> objects, so views see exactly the types they see with an in-process session.
/// </summary>
/// <remarks>
/// <para>
/// Catalog types are only built by a <see cref="SensorSampler"/>, so the mirror runs one with "mirror providers":
/// one per run of sensors from the same collector provider, which declare the collector's components and sensors and
/// write the received values. Sensor ids, names, kinds, roles, costs, components, properties and provider names come
/// out identical; the catalog <see cref="SensorCatalog.Version"/> is local (it counts mirror rebuilds).
/// </para>
/// <para>
/// Only the client's receive thread calls <see cref="SetCatalog"/>, <see cref="ApplyFrame"/> and
/// <see cref="Blank"/>; <see cref="Latest"/> and <see cref="Request"/> are safe on any thread.
/// </para>
/// </remarks>
internal sealed class CatalogMirror : IDisposable
{
    private readonly FrameClock _clock = new();
    private readonly SensorSampler _sampler;
    private readonly SensorSnapshotStore _store = new();
    private double[] _values = [];
    private int _remoteVersion = -1;

    public CatalogMirror()
    {
        _sampler = new SensorSampler([], null, _clock);
        _sampler.AddSink(_store);
    }

    /// <summary>The latest values; captured when asked (the store keeps one snapshot per frame), not per frame.</summary>
    public SensorSnapshot Latest => _store.Capture();

    /// <summary>The collector's version of the mirrored catalog, or -1 before the first catalog.</summary>
    public int RemoteVersion => Volatile.Read(ref _remoteVersion);

    /// <summary>Keeps an on-demand sensor active locally, so its received values are not blanked as idle.</summary>
    public IDisposable Request(SensorId sensor) => _sampler.Request(sensor);

    /// <summary>Replaces the catalog; takes effect with the next frame.</summary>
    public void SetCatalog(CatalogMessage catalog)
    {
        var values = new double[catalog.Sensors.Count];
        values.AsSpan().Fill(double.NaN);
        var providers = new List<ISensorProvider>();
        var start = 0;
        for (var i = 1; i <= catalog.Sensors.Count; i++)
        {
            if (i == catalog.Sensors.Count || !string.Equals(catalog.Sensors[i].Provider, catalog.Sensors[start].Provider,
                    StringComparison.Ordinal))
            {
                providers.Add(new MirrorProvider(this, catalog, start, i - start, providers.Count == 0));
                start = i;
            }
        }

        if (providers.Count == 0)
        {
            // Components without sensors still belong in the catalog.
            providers.Add(new MirrorProvider(this, catalog, 0, 0, declareComponents: true));
        }

        _values = values;
        _sampler.SetProviders(providers);
        Volatile.Write(ref _remoteVersion, catalog.Version);
    }

    /// <summary>
    /// Decodes a <see cref="MessageType.Frame"/> payload straight into the mirror's values and publishes it, without
    /// allocating. Returns false when it does not belong to the mirrored catalog.
    /// </summary>
    /// <exception cref="ProtocolException">The payload is malformed.</exception>
    public bool ApplyFrame(ref MessageReader reader)
    {
        var version = reader.ReadInt32();
        reader.ReadInt64();
        var time = reader.ReadTime();
        if (version != _remoteVersion || !reader.TryReadDoubles(_values))
        {
            return false;
        }

        Publish(time);
        return true;
    }

    /// <summary>Publishes a received frame. Returns false when it does not belong to the mirrored catalog.</summary>
    public bool ApplyFrame(FrameMessage frame)
    {
        if (frame.CatalogVersion != _remoteVersion || frame.Values.Length != _values.Length)
        {
            return false;
        }

        frame.Values.AsSpan().CopyTo(_values);
        Publish(frame.Time);
        return true;
    }

    /// <summary>Publishes a frame with every value unavailable (the collector is gone), keeping the catalog.</summary>
    public void Blank()
    {
        _values.AsSpan().Fill(double.NaN);
        Publish(DateTimeOffset.UtcNow);
    }

    public void Dispose() => _sampler.Dispose();

    private void Publish(DateTimeOffset time)
    {
        _clock.Now = time;
        _sampler.SampleOnce();
    }

    private ReadOnlySpan<double> Values(int start, int count) => _values.AsSpan(start, count);

    /// <summary>Wall clock that returns the time of the frame being published, so snapshots carry the collector's time.</summary>
    private sealed class FrameClock : TimeProvider
    {
        private long _utcTicks = DateTimeOffset.UtcNow.UtcTicks;

        public DateTimeOffset Now
        {
            set => Volatile.Write(ref _utcTicks, value.UtcTicks);
        }

        public override DateTimeOffset GetUtcNow() => new(Volatile.Read(ref _utcTicks), TimeSpan.Zero);
    }

    /// <summary>Declares a run of the collector's sensors and writes their received values.</summary>
    private sealed class MirrorProvider(CatalogMirror owner, CatalogMessage catalog, int start, int count,
        bool declareComponents) : ISensorProvider
    {
        private readonly SensorHandle[] _handles = new SensorHandle[count];

        public string Name { get; } = count > 0 ? catalog.Sensors[start].Provider : "remote";

        public TimeSpan MinimumInterval => TimeSpan.Zero;

        public void Discover(ISensorRegistrar registrar)
        {
            if (declareComponents)
            {
                foreach (var c in catalog.Components)
                {
                    var properties = new Dictionary<string, string>(c.Properties.Count, StringComparer.Ordinal);
                    foreach (var (key, value) in c.Properties)
                    {
                        properties[key] = value;
                    }

                    registrar.AddComponent(new ComponentInfo(new ComponentId(c.Id), c.Kind, c.Name,
                        c.Parent is null ? null : new ComponentId(c.Parent), properties));
                }
            }

            for (var i = 0; i < count; i++)
            {
                var s = catalog.Sensors[start + i];
                // The codec guarantees "{component}/{key}" with a non-empty key.
                var key = s.Id[(s.Component.Length + 1)..];
                _handles[i] = registrar.AddSensor(new SensorInfo(new ComponentId(s.Component), key, s.Name, s.Kind, s.Role,
                    s.Cost));
            }
        }

        public SampleStatus Sample(SensorWriter writer, in SampleContext context)
        {
            var values = owner.Values(start, count);
            for (var i = 0; i < values.Length; i++)
            {
                writer.Set(_handles[i], values[i]);
            }

            return SampleStatus.Ok;
        }

        public void Dispose()
        {
        }
    }
}
