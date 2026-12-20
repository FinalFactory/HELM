using Helm.Core.Sensors;

namespace Helm.Core.Tests.Fakes;

/// <summary>
/// Drives one provider directly, without a sampler: discovery through the real registrar, sampling through the
/// real <see cref="SensorWriter"/>, with every slot reset to NaN first exactly like the sampler does.
/// </summary>
internal sealed class ProviderHarness
{
    private ProviderRegistration _registration = ProviderRegistration.Empty;
    private double[] _values = [];
    private bool[] _active = [];
    private long _timestamp = 1_000;

    public ProviderHarness(ISensorProvider provider)
    {
        Provider = provider;
        Discover();
    }

    public ISensorProvider Provider { get; }

    public IReadOnlyList<ComponentInfo> Components => _registration.Components;

    public IEnumerable<string> Ids => _registration.Sensors.Select(static s => s.Id.Value);

    public void Discover()
    {
        var registration = new ProviderRegistration();
        Provider.Discover(registration);
        registration.Seal();
        _registration = registration;
        _values = new double[registration.Sensors.Count];
        _values.AsSpan().Fill(double.NaN);
        _active = new bool[registration.Sensors.Count];
        _active.AsSpan().Fill(true);
    }

    /// <summary>First sample after discovery: providers only prime their counters.</summary>
    public SampleStatus Prime() => Sample(TimeSpan.Zero, isFirstSample: true);

    public SampleStatus Sample(TimeSpan elapsed, bool isFirstSample = false)
    {
        _timestamp += elapsed.Ticks;
        _values.AsSpan().Fill(double.NaN);
        var context = SampleContext.Create(_timestamp, elapsed, isFirstSample);
        return Provider.Sample(new SensorWriter(_values, _active), in context);
    }

    public SampleStatus SampleSeconds(double seconds) => Sample(TimeSpan.FromSeconds(seconds));

    public bool Has(string id) => _registration.Sensors.Any(s => s.Id.Value == id);

    public SensorInfo Info(string id) => _registration.Sensors.Single(s => s.Id.Value == id).Info;

    public ComponentInfo Component(string id) => _registration.Components.Single(c => c.Id.Value == id);

    public double this[string id]
    {
        get
        {
            for (var i = 0; i < _registration.Sensors.Count; i++)
            {
                if (_registration.Sensors[i].Id.Value == id)
                {
                    return _values[i];
                }
            }

            throw new KeyNotFoundException($"Sensor '{id}' was not declared. Declared: {string.Join(", ", Ids)}");
        }
    }
}
