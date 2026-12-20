using System.Runtime.Versioning;
using Helm.Core.Sensors;
using Helm.Platform.Windows.Pdh;
using static Helm.Platform.Windows.Interop.NativeMethods;

namespace Helm.Platform.Windows.Providers;

/// <summary>
/// ACPI thermal zones from <c>\Thermal Zone Information(*)</c>. Many desktop firmwares report a constant
/// placeholder here; the value is passed on as reported because the provider cannot tell a fake one from a real one.
/// </summary>
/// <remarks>
/// Zones that appear, disappear or are renamed are a topology change. The provider keeps no delta state (temperatures
/// are instantaneous), so a change needs no care beyond declaring the new set.
/// </remarks>
[SupportedOSPlatform("windows")]
internal sealed class ThermalZoneProvider : ISensorProvider
{
    private const string HighPrecisionPath = @"\Thermal Zone Information(*)\High Precision Temperature";
    private const string KelvinPath = @"\Thermal Zone Information(*)\Temperature";

    private PdhQuery? _query;
    private PdhCounter? _counter;
    private bool _tenthsOfKelvin;
    private string[] _instances = [];
    private SensorHandle[] _handles = [];

    public string Name => "windows.thermal";

    public TimeSpan MinimumInterval => TimeSpan.FromSeconds(2);

    /// <summary>Why this provider cannot work here, or null when it can.</summary>
    public static string? Probe()
    {
        using var query = PdhQuery.TryOpen();
        if (query is null)
        {
            return "windows.thermal: PDH is not available.";
        }

        var counter = query.TryAddCounter(HighPrecisionPath) ?? query.TryAddCounter(KelvinPath);
        return counter is not null && query.Collect() && counter.TryGetArray(out var items) && items.Count > 0
            ? null
            : "windows.thermal: the firmware exposes no ACPI thermal zones.";
    }

    public void Discover(ISensorRegistrar registrar)
    {
        ArgumentNullException.ThrowIfNull(registrar);
        Close();
        _instances = [];
        _handles = [];

        _query = PdhQuery.TryOpen() ?? throw new InvalidOperationException("PDH is not available.");
        _counter = _query.TryAddCounter(HighPrecisionPath);
        _tenthsOfKelvin = _counter is not null;
        _counter ??= _query.TryAddCounter(KelvinPath);
        if (_counter is null || !_query.Collect() || !_counter.TryGetArray(out var items))
        {
            registrar.AddDiagnostic("The firmware exposes no ACPI thermal zones right now.");
            return;
        }

        var instances = new string[items.Count];
        var handles = new SensorHandle[items.Count];
        var components = new ComponentIdSet();
        for (var i = 0; i < items.Count; i++)
        {
            var instance = items.GetName(i).ToString();
            instances[i] = instance;
            if (string.IsNullOrWhiteSpace(instance))
            {
                continue;
            }

            // Two names that sanitize to one id (\_TZ.TZ00 and _TZ_TZ00) get a -2 suffix instead of colliding.
            var component = components.Claim(ComponentIds.Other("thermal", instance));
            registrar.AddComponent(new ComponentInfo(component, ComponentKind.ThermalZone,
                "ACPI thermal zone " + instance, ComponentIds.System,
                new Dictionary<string, string> { [ComponentProperties.Key] = instance }));
            handles[i] = registrar.AddSensor(new SensorInfo(component, "temperature", "Temperature",
                SensorKind.Temperature, SensorRole.None, SensorCost.Medium));
        }

        _instances = instances;
        _handles = handles;
    }

    public SampleStatus Sample(SensorWriter writer, in SampleContext context)
    {
        if (_query is null || _counter is null)
        {
            // Nothing declared: the zone object is missing entirely.
            return SampleStatus.Ok;
        }

        if (!_query.Collect(out var status) || !_counter.TryGetArray(out var items))
        {
            // PDH reports an object without instances as a failed collection (PDH_NO_DATA): with no zones declared that
            // is the normal state, and with zones declared they are gone.
            if (status == PdhNoData)
            {
                return _instances.Length == 0 ? SampleStatus.Ok : SampleStatus.TopologyChanged;
            }

            return SampleStatus.Failed;
        }

        var changed = items.Count != _instances.Length;
        for (var i = 0; i < items.Count; i++)
        {
            var index = IndexOf(items.GetName(i), i);
            if (index < 0)
            {
                changed = true;
                continue;
            }

            if (_handles[index].IsValid && items.TryGetValue(i, out var raw))
            {
                writer.Set(_handles[index], ThermalZoneMath.ToCelsius(raw, _tenthsOfKelvin));
            }
        }

        return changed ? SampleStatus.TopologyChanged : SampleStatus.Ok;
    }

    public void Dispose() => Close();

    /// <summary>Finds an instance; PDH normally keeps the order, so the expected position is tried first.</summary>
    private int IndexOf(ReadOnlySpan<char> name, int expected)
    {
        if (expected < _instances.Length && name.SequenceEqual(_instances[expected]))
        {
            return expected;
        }

        for (var i = 0; i < _instances.Length; i++)
        {
            if (name.SequenceEqual(_instances[i]))
            {
                return i;
            }
        }

        return -1;
    }

    private void Close()
    {
        _query?.Dispose();
        _query = null;
        _counter = null;
    }
}

/// <summary>Thermal zone unit conversion. Pure so it is testable on any OS.</summary>
internal static class ThermalZoneMath
{
    /// <summary>Converts a raw counter value to °C, or NaN when it cannot be a temperature.</summary>
    /// <param name="raw">Counter value.</param>
    /// <param name="tenthsOfKelvin">
    /// True for <c>High Precision Temperature</c> (0.1 K), false for <c>Temperature</c> (K).
    /// </param>
    public static double ToCelsius(double raw, bool tenthsOfKelvin)
    {
        var kelvin = tenthsOfKelvin ? raw / 10 : raw;

        // Zero Kelvin is what an unpopulated zone reports, never a reading.
        return double.IsFinite(kelvin) && kelvin > 0 ? kelvin - 273.15 : double.NaN;
    }
}
