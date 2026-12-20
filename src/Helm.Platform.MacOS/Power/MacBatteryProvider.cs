using System.Runtime.Versioning;
using Helm.Core.Sensors;
using Helm.Platform.MacOS.Interop;

namespace Helm.Platform.MacOS.Power;

/// <summary>
/// Internal battery from the <c>AppleSmartBattery</c> IOService registry properties (what <c>ioreg -rc
/// AppleSmartBattery</c> shows). Desktops have no such service, so <see cref="TryCreate"/> returns null there.
/// </summary>
/// <remarks>
/// Units as published by the driver: <c>Voltage</c> mV, <c>Amperage</c> mA (signed, negative while discharging),
/// <c>AppleRawCurrentCapacity</c>/<c>AppleRawMaxCapacity</c> mAh, <c>TimeRemaining</c> minutes (65535 while the
/// estimate is not ready). On Apple Silicon <c>CurrentCapacity</c>/<c>MaxCapacity</c> are percent, on Intel mAh;
/// their ratio is the charge level either way. Each property read is one IPC round trip, hence the 5 s interval.
/// </remarks>
[SupportedOSPlatform("macos")]
internal sealed class MacBatteryProvider : ISensorProvider
{
    private static readonly ComponentId Component = ComponentIds.Battery("internal");

    private readonly CFKey _currentCapacity = new("CurrentCapacity");
    private readonly CFKey _maxCapacity = new("MaxCapacity");
    private readonly CFKey _rawCurrentCapacity = new("AppleRawCurrentCapacity");
    private readonly CFKey _rawMaxCapacity = new("AppleRawMaxCapacity");
    private readonly CFKey _designCapacity = new("DesignCapacity");
    private readonly CFKey _voltage = new("Voltage");
    private readonly CFKey _amperage = new("Amperage");
    private readonly CFKey _instantAmperage = new("InstantAmperage");
    private readonly CFKey _externalConnected = new("ExternalConnected");
    private readonly CFKey _timeRemaining = new("TimeRemaining");
    private readonly CFKey _cycleCount = new("CycleCount");
    private readonly CFKey _batteryInstalled = new("BatteryInstalled");
    private readonly CFKey _deviceName = new("DeviceName");
    private readonly CFKey _manufacturer = new("Manufacturer");
    private readonly CFKey _serial = new("Serial");

    private uint _service;
    private CFKey? _amperageKey;
    private SensorHandle _level;
    private SensorHandle _power;
    private SensorHandle _voltageSensor;
    private SensorHandle _current;
    private SensorHandle _time;
    private SensorHandle _energy;
    private SensorHandle _energyFull;
    private SensorHandle _cycles;

    private MacBatteryProvider(uint service) => _service = service;

    public string Name => "macos.battery";

    public TimeSpan MinimumInterval => TimeSpan.FromSeconds(5);

    /// <summary>Returns the provider, or null when the machine has no installed battery.</summary>
    public static MacBatteryProvider? TryCreate()
    {
        var service = NativeMethods.IOServiceGetMatchingService(NativeMethods.IOMainPortDefault,
            IORegistry.Matching("AppleSmartBattery\0"u8));
        if (service == 0)
        {
            return null;
        }

        MacBatteryProvider? provider = null;
        try
        {
            provider = new MacBatteryProvider(service);
        }
        finally
        {
            if (provider is null)
            {
                IORegistry.Release(service);
            }
        }

        if (IORegistry.TryGetBoolean(service, provider._batteryInstalled, out var installed) && !installed)
        {
            provider.Dispose();
            return null;
        }

        return provider;
    }

    public void Discover(ISensorRegistrar registrar)
    {
        ArgumentNullException.ThrowIfNull(registrar);
        ObjectDisposedException.ThrowIf(_service == 0, this);

        var properties = new Dictionary<string, string>();
        AddProperty(properties, ComponentProperties.Model, IORegistry.GetString(_service, _deviceName));
        AddProperty(properties, ComponentProperties.Vendor, IORegistry.GetString(_service, _manufacturer));
        AddProperty(properties, ComponentProperties.SerialNumber, IORegistry.GetString(_service, _serial));
        if (IORegistry.TryGetInt64(_service, _designCapacity, out var design) && design > 0)
        {
            // Backend-specific: design charge in mAh as the gas gauge reports it.
            properties["design-capacity-mah"] = ComponentProperties.FormatInteger((ulong)design);
        }

        registrar.AddComponent(new ComponentInfo(Component, ComponentKind.Battery, "Battery", ComponentIds.System,
            properties));

        var hasLevel = Has(_currentCapacity) && Has(_maxCapacity);
        var hasVoltage = Has(_voltage);
        _amperageKey = Has(_amperage) ? _amperage : Has(_instantAmperage) ? _instantAmperage : null;

        _level = hasLevel ? Add(registrar, "level", "Charge", SensorKind.Level, SensorRole.BatteryLevel) : default;
        _voltageSensor = hasVoltage ? Add(registrar, "voltage", "Voltage", SensorKind.Voltage) : default;
        _current = _amperageKey is not null ? Add(registrar, "current", "Current", SensorKind.Current) : default;
        _power = hasVoltage && _amperageKey is not null
            ? Add(registrar, "power", "Power", SensorKind.Power, SensorRole.BatteryPower)
            : default;
        _time = Has(_timeRemaining)
            ? Add(registrar, "time-remaining", "Time remaining", SensorKind.Duration, SensorRole.BatteryTimeRemaining)
            : default;
        _energy = hasVoltage && Has(_rawCurrentCapacity)
            ? Add(registrar, "energy", "Energy", SensorKind.Energy)
            : default;
        _energyFull = hasVoltage && Has(_rawMaxCapacity)
            ? Add(registrar, "energy-full", "Full charge energy", SensorKind.Energy)
            : default;
        _cycles = Has(_cycleCount) ? Add(registrar, "cycles", "Cycle count", SensorKind.Count) : default;
    }

    public SampleStatus Sample(SensorWriter writer, in SampleContext context)
    {
        ObjectDisposedException.ThrowIf(_service == 0, this);
        var any = false;

        if (_level.IsValid && TryGet(_currentCapacity, out var current) && TryGet(_maxCapacity, out var max))
        {
            writer.Set(_level, BatteryMath.LevelPercent(current, max));
            any = true;
        }

        var hasVoltage = TryGet(_voltage, out var millivolts) && millivolts > 0;
        if (hasVoltage && _voltageSensor.IsValid)
        {
            writer.Set(_voltageSensor, millivolts / 1000.0);
            any = true;
        }

        var hasCurrent = false;
        long milliamps = 0;
        if (_amperageKey is not null && TryGet(_amperageKey, out var rawAmperage))
        {
            milliamps = BatteryMath.ToSigned(rawAmperage);
            hasCurrent = true;
            writer.Set(_current, milliamps / 1000.0);
            any = true;
            if (hasVoltage && _power.IsValid)
            {
                writer.Set(_power, BatteryMath.PowerWatts(millivolts, milliamps));
            }
        }

        if (_time.IsValid && TryGet(_timeRemaining, out var minutes))
        {
            // ExternalConnected is the reliable "on battery" flag; without it a negative current means discharging.
            var discharging = IORegistry.TryGetBoolean(_service, _externalConnected, out var external)
                ? !external
                : hasCurrent && milliamps < 0;
            writer.Set(_time, BatteryMath.TimeToEmptySeconds(minutes, discharging));
        }

        if (hasVoltage && _energy.IsValid && TryGet(_rawCurrentCapacity, out var rawCurrent))
        {
            writer.Set(_energy, BatteryMath.EnergyJoules(rawCurrent, millivolts));
        }

        if (hasVoltage && _energyFull.IsValid && TryGet(_rawMaxCapacity, out var rawMax))
        {
            writer.Set(_energyFull, BatteryMath.EnergyJoules(rawMax, millivolts));
        }

        if (_cycles.IsValid && TryGet(_cycleCount, out var cycles) && cycles >= 0)
        {
            writer.Set(_cycles, cycles);
        }

        return any ? SampleStatus.Ok : SampleStatus.Failed;
    }

    public void Dispose()
    {
        if (_service == 0)
        {
            return;
        }

        IORegistry.Release(_service);
        _service = 0;
        foreach (var key in (ReadOnlySpan<CFKey>)[_currentCapacity, _maxCapacity, _rawCurrentCapacity,
                     _rawMaxCapacity, _designCapacity, _voltage, _amperage, _instantAmperage, _externalConnected,
                     _timeRemaining, _cycleCount, _batteryInstalled, _deviceName, _manufacturer, _serial])
        {
            key.Dispose();
        }
    }

    private bool Has(CFKey key) => TryGet(key, out _);

    private bool TryGet(CFKey key, out long value) => IORegistry.TryGetInt64(_service, key, out value);

    private static SensorHandle Add(ISensorRegistrar registrar, string key, string name, SensorKind kind,
        SensorRole role = SensorRole.None) =>
        registrar.AddSensor(new SensorInfo(Component, key, name, kind, role));

    private static void AddProperty(Dictionary<string, string> properties, string key, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            properties[key] = value;
        }
    }
}

/// <summary>Battery unit conversions. Pure, so they are tested on any OS.</summary>
internal static class BatteryMath
{
    /// <summary>The driver's "time not known yet" marker for <c>TimeRemaining</c>/<c>AvgTimeToEmpty</c>.</summary>
    public const long UnknownMinutes = 65535;

    /// <summary>Charge in percent of the current full capacity, or NaN when the capacity is unknown.</summary>
    public static double LevelPercent(long current, long max) =>
        max <= 0 || current < 0 ? double.NaN : Math.Clamp(100.0 * current / max, 0, 100);

    /// <summary>
    /// Signed current in mA. The driver stores a signed value in a 64-bit CFNumber, which reads back correctly as
    /// SInt64; some firmware stores the 32-bit two's complement instead (4294967xxx), which is folded back here.
    /// </summary>
    public static long ToSigned(long raw) =>
        raw is > int.MaxValue and <= uint.MaxValue ? unchecked((int)(uint)raw) : raw;

    /// <summary>Power in watts from mV and signed mA: negative while discharging.</summary>
    public static double PowerWatts(long millivolts, long milliamps) => millivolts * (double)milliamps / 1_000_000.0;

    /// <summary>
    /// Energy in joules from a charge in mAh at the present voltage in mV (1 mAh x 1 mV = 3.6 mJ). The pack's voltage
    /// varies with charge, so this is the energy at the present voltage, not an integral over the discharge curve.
    /// </summary>
    public static double EnergyJoules(long milliampHours, long millivolts) =>
        milliampHours < 0 || millivolts <= 0 ? double.NaN : milliampHours * (double)millivolts * 3.6e-3;

    /// <summary>
    /// Time until empty in seconds, only while discharging; NaN while charging or on AC (the driver then reports the
    /// time to full or 0) and while the estimate is not ready.
    /// </summary>
    public static double TimeToEmptySeconds(long minutes, bool discharging) =>
        !discharging || minutes is < 0 or >= UnknownMinutes ? double.NaN : minutes * 60.0;
}
