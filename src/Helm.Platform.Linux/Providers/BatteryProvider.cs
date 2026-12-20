using System.Globalization;
using Helm.Core.Sensors;
using Helm.Platform.Linux.IO;

namespace Helm.Platform.Linux.Providers;

/// <summary>
/// Batteries from <c>/sys/class/power_supply</c> (entries whose <c>type</c> is <c>Battery</c>): charge level,
/// power (negative while discharging), remaining and full energy, voltage, and the remaining time derived from
/// energy and power. Batteries of peripherals (<c>scope</c> = <c>Device</c>) get no roles, so "the battery" in
/// the UI is always the system's.
/// </summary>
/// <remarks>
/// Registered even on machines without a battery: at every sample (at most every <see cref="MinimumInterval"/>) the
/// class directory is compared with the entries seen at discovery, so a Bluetooth mouse or headset battery that
/// connects later, or a swapped laptop battery, is picked up (<see cref="SampleStatus.TopologyChanged"/>).
/// </remarks>
internal sealed class BatteryProvider : ISensorProvider
{
    // 1 µWh = 3600 µJ = 3.6e-3 J.
    private const double JoulesPerMicrowattHour = 3.6e-3;

    private readonly LinuxPlatformOptions _options;
    private readonly SysfsClassWatch _watch;
    private Battery[] _batteries = [];

    public BatteryProvider(LinuxPlatformOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options;
        // Checked at every sample: the provider runs at most every MinimumInterval anyway.
        _watch = new SysfsClassWatch(ClassDirectory(options), TimeSpan.Zero);
    }

    public string Name => "linux.power_supply";

    /// <summary>Battery drivers update their values every few seconds at most; polling faster wastes wakeups.</summary>
    public TimeSpan MinimumInterval => TimeSpan.FromSeconds(5);

    public static string ClassDirectory(LinuxPlatformOptions options) =>
        Path.Join(options.SysRoot, "class", "power_supply");

    public void Discover(ISensorRegistrar registrar)
    {
        ArgumentNullException.ThrowIfNull(registrar);
        Release();
        _watch.Snapshot();
        var batteries = new List<Battery>();
        var ids = new ComponentIdSet();
        try
        {
            foreach (var directory in FindBatteries(_options))
            {
                var unreadable = new List<string>();
                var battery = Battery.Open(directory, unreadable);
                batteries.Add(battery);
                var key = SysfsLinks.LastSegment(directory);
                if (unreadable.Count > 0)
                {
                    registrar.AddDiagnostic($"power_supply {key}: {string.Join(", ", unreadable)} exist but cannot " +
                        "be read (firmware without these values); not offered.");
                }

                Declare(registrar, battery, directory, ids.Claim(ComponentIds.Battery(key)), key);
            }
        }
        catch
        {
            foreach (var battery in batteries)
            {
                battery.Dispose();
            }

            throw;
        }

        _batteries = [.. batteries];
    }

    public SampleStatus Sample(SensorWriter writer, in SampleContext context)
    {
        if (_watch.IsDue(context) && !context.IsFirstSample && _watch.HasChanged())
        {
            return SampleStatus.TopologyChanged;
        }

        var any = false;
        foreach (var battery in _batteries)
        {
            any |= battery.Sample(writer);
        }

        return any || _batteries.Length == 0 ? SampleStatus.Ok : SampleStatus.Failed;
    }

    public void Dispose() => Release();

    /// <summary>Parses the <c>status</c> attribute.</summary>
    internal static BatteryStatus ParseStatus(ReadOnlySpan<byte> content)
    {
        var status = Ascii.Trim(content);
        return status.SequenceEqual("Discharging"u8) ? BatteryStatus.Discharging
            : status.SequenceEqual("Charging"u8) ? BatteryStatus.Charging
            : status.SequenceEqual("Full"u8) ? BatteryStatus.Full
            : status.SequenceEqual("Not charging"u8) ? BatteryStatus.NotCharging
            : BatteryStatus.Unknown;
    }

    /// <summary>
    /// Signed battery power in watts from the magnitude reported by the driver and the status: negative while
    /// discharging. Drivers disagree on the sign of <c>power_now</c>/<c>current_now</c>, so the status decides;
    /// with an unknown status only a negative reading (the kernel ABI's sign for discharging) is trusted.
    /// </summary>
    internal static double SignedPower(double reportedWatts, BatteryStatus status) => status switch
    {
        BatteryStatus.Discharging => -Math.Abs(reportedWatts),
        BatteryStatus.Charging or BatteryStatus.Full or BatteryStatus.NotCharging => Math.Abs(reportedWatts),
        _ => reportedWatts < 0 ? reportedWatts : double.NaN,
    };

    private static List<string> FindBatteries(LinuxPlatformOptions options)
    {
        var root = ClassDirectory(options);
        if (!Directory.Exists(root))
        {
            return [];
        }

        return [.. Directory.GetDirectories(root)
            .Where(static d => SysFile.ReadAllTextOrNull(Path.Join(d, "type")) == "Battery")
            .Order(StringComparer.Ordinal)];
    }

    private static void Declare(ISensorRegistrar registrar, Battery battery, string directory, ComponentId id,
        string key)
    {
        var model = SysFile.ReadAllTextOrNull(Path.Join(directory, "model_name"));
        var properties = new Dictionary<string, string> { [ComponentProperties.Key] = key };
        AddProperty(properties, ComponentProperties.Model, model);
        AddProperty(properties, ComponentProperties.Vendor,
            SysFile.ReadAllTextOrNull(Path.Join(directory, "manufacturer")));
        AddProperty(properties, ComponentProperties.SerialNumber,
            SysFile.ReadAllTextOrNull(Path.Join(directory, "serial_number")));
        AddProperty(properties, "technology", SysFile.ReadAllTextOrNull(Path.Join(directory, "technology")));
        var scope = SysFile.ReadAllTextOrNull(Path.Join(directory, "scope"));
        AddProperty(properties, "scope", scope);
        registrar.AddComponent(new ComponentInfo(id, ComponentKind.Battery,
            string.IsNullOrWhiteSpace(model) ? key : model, ComponentIds.System, properties));

        var system = scope != "Device";
        if (battery.HasLevel)
        {
            battery.Level = registrar.AddSensor(new SensorInfo(id, "level", "Charge level", SensorKind.Level,
                system ? SensorRole.BatteryLevel : SensorRole.None));
        }

        if (battery.HasPower)
        {
            battery.Power = registrar.AddSensor(new SensorInfo(id, "power", "Power", SensorKind.Power,
                system ? SensorRole.BatteryPower : SensorRole.None));
        }

        if (battery.HasEnergy)
        {
            battery.Energy = registrar.AddSensor(new SensorInfo(id, "energy", "Remaining energy", SensorKind.Energy));
        }

        if (battery.HasEnergyFull)
        {
            battery.EnergyFull = registrar.AddSensor(new SensorInfo(id, "energy/full", "Full capacity",
                SensorKind.Energy));
        }

        if (battery.HasEnergyDesign)
        {
            battery.EnergyDesign = registrar.AddSensor(new SensorInfo(id, "energy/design", "Design capacity",
                SensorKind.Energy));
        }

        if (battery.HasEnergy && battery.HasPower)
        {
            battery.TimeRemaining = registrar.AddSensor(new SensorInfo(id, "time-remaining", "Time remaining",
                SensorKind.Duration, system ? SensorRole.BatteryTimeRemaining : SensorRole.None));
        }

        if (battery.VoltageNow is not null)
        {
            battery.Voltage = registrar.AddSensor(new SensorInfo(id, "voltage", "Voltage", SensorKind.Voltage));
        }
    }

    private static void AddProperty(Dictionary<string, string> properties, string key, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            properties[key] = value;
        }
    }

    private void Release()
    {
        foreach (var battery in _batteries)
        {
            battery.Dispose();
        }

        _batteries = [];
    }

    /// <summary>Open attribute files of one battery. Attributes the driver lacks are null.</summary>
    private sealed class Battery : IDisposable
    {
        private SysFile? _capacity;
        private SysFile? _status;
        private SysFile? _powerNow;
        private SysFile? _currentNow;
        private SysFile? _energyNow;
        private SysFile? _energyFull;
        private SysFile? _energyFullDesign;
        private SysFile? _chargeNow;
        private SysFile? _chargeFull;
        private SysFile? _chargeFullDesign;

        /// <summary>Minimum design voltage in volts, to turn charge (µAh) into energy; NaN when unknown.</summary>
        private double _voltageMinDesign = double.NaN;

        public SysFile? VoltageNow { get; private set; }

        public SensorHandle Level;
        public SensorHandle Power;
        public SensorHandle Energy;
        public SensorHandle EnergyFull;
        public SensorHandle EnergyDesign;
        public SensorHandle TimeRemaining;
        public SensorHandle Voltage;

        public bool HasLevel => _capacity is not null || (_energyNow is not null && _energyFull is not null) ||
            (_chargeNow is not null && _chargeFull is not null);

        public bool HasPower => _status is not null && (_powerNow is not null ||
            (_currentNow is not null && VoltageNow is not null));

        public bool HasEnergy => _energyNow is not null || (_chargeNow is not null && HasVoltageMinDesign);

        public bool HasEnergyFull => _energyFull is not null || (_chargeFull is not null && HasVoltageMinDesign);

        public bool HasEnergyDesign =>
            _energyFullDesign is not null || (_chargeFullDesign is not null && HasVoltageMinDesign);

        private bool HasVoltageMinDesign => double.IsFinite(_voltageMinDesign) && _voltageMinDesign > 0;

        /// <param name="directory">The power supply's directory.</param>
        /// <param name="unreadable">Receives the attributes that exist but did not read as a number.</param>
        public static Battery Open(string directory, List<string> unreadable)
        {
            var battery = new Battery();
            try
            {
                battery._capacity = OpenNumber(directory, "capacity", unreadable);
                battery._status = SysFile.TryOpen(Path.Join(directory, "status"), 64);
                battery._powerNow = OpenNumber(directory, "power_now", unreadable);
                battery._currentNow = OpenNumber(directory, "current_now", unreadable);
                battery.VoltageNow = OpenNumber(directory, "voltage_now", unreadable);
                battery._energyNow = OpenNumber(directory, "energy_now", unreadable);
                battery._energyFull = OpenNumber(directory, "energy_full", unreadable);
                battery._energyFullDesign = OpenNumber(directory, "energy_full_design", unreadable);
                battery._chargeNow = OpenNumber(directory, "charge_now", unreadable);
                battery._chargeFull = OpenNumber(directory, "charge_full", unreadable);
                battery._chargeFullDesign = OpenNumber(directory, "charge_full_design", unreadable);
                if (long.TryParse(SysFile.ReadAllTextOrNull(Path.Join(directory, "voltage_min_design")),
                        NumberStyles.None, CultureInfo.InvariantCulture, out var microvolts) && microvolts > 0)
                {
                    battery._voltageMinDesign = microvolts * 1e-6;
                }

                return battery;
            }
            catch
            {
                battery.Dispose();
                throw;
            }
        }

        /// <returns>True if anything was read.</returns>
        public bool Sample(SensorWriter writer)
        {
            var any = false;
            var status = BatteryStatus.Unknown;
            if (_status is not null && _status.TryRead(out var statusText))
            {
                status = ParseStatus(statusText);
                any = true;
            }

            if (Level.IsValid && TryReadLevel(out var level))
            {
                writer.Set(Level, Math.Clamp(level, 0, 100));
                any = true;
            }

            var watts = double.NaN;
            if (Power.IsValid && TryReadPower(out var reported))
            {
                watts = SignedPower(reported, status);
                writer.Set(Power, watts);
                any = true;
            }

            var joules = double.NaN;
            if (Energy.IsValid && TryReadEnergy(_energyNow, _chargeNow, out joules))
            {
                writer.Set(Energy, joules);
                any = true;
            }

            if (EnergyFull.IsValid && TryReadEnergy(_energyFull, _chargeFull, out var full))
            {
                writer.Set(EnergyFull, full);
                any = true;
            }

            if (EnergyDesign.IsValid && TryReadEnergy(_energyFullDesign, _chargeFullDesign, out var design))
            {
                writer.Set(EnergyDesign, design);
                any = true;
            }

            // Only a discharging battery has an honest "time remaining" from these two values; at zero power the
            // time is unbounded, which is not a number either.
            if (TimeRemaining.IsValid && status == BatteryStatus.Discharging && double.IsFinite(joules) &&
                double.IsFinite(watts) && watts < 0)
            {
                writer.Set(TimeRemaining, joules / -watts);
            }

            if (Voltage.IsValid && VoltageNow!.TryReadInt64(out var microvolts))
            {
                writer.Set(Voltage, microvolts * 1e-6);
                any = true;
            }

            return any;
        }

        public void Dispose()
        {
            _capacity?.Dispose();
            _status?.Dispose();
            _powerNow?.Dispose();
            _currentNow?.Dispose();
            VoltageNow?.Dispose();
            _energyNow?.Dispose();
            _energyFull?.Dispose();
            _energyFullDesign?.Dispose();
            _chargeNow?.Dispose();
            _chargeFull?.Dispose();
            _chargeFullDesign?.Dispose();
        }

        private bool TryReadLevel(out double percent)
        {
            percent = double.NaN;
            if (_capacity is not null)
            {
                if (!_capacity.TryReadInt64(out var capacity))
                {
                    return false;
                }

                percent = capacity;
                return true;
            }

            // Drivers without "capacity" still report the fill as now/full in energy or charge units.
            var (now, full) = _energyNow is not null ? (_energyNow, _energyFull) : (_chargeNow, _chargeFull);
            if (now is null || full is null || !now.TryReadInt64(out var nowValue) ||
                !full.TryReadInt64(out var fullValue) || fullValue <= 0)
            {
                return false;
            }

            percent = 100.0 * nowValue / fullValue;
            return true;
        }

        private bool TryReadPower(out double watts)
        {
            watts = double.NaN;
            if (_powerNow is not null)
            {
                if (!_powerNow.TryReadInt64(out var microwatts))
                {
                    return false;
                }

                watts = microwatts * 1e-6;
                return true;
            }

            if (_currentNow is null || VoltageNow is null || !_currentNow.TryReadInt64(out var microamps) ||
                !VoltageNow.TryReadInt64(out var microvolts))
            {
                return false;
            }

            watts = microamps * 1e-6 * (microvolts * 1e-6);
            return true;
        }

        private bool TryReadEnergy(SysFile? energy, SysFile? charge, out double joules)
        {
            joules = double.NaN;
            if (energy is not null)
            {
                if (!energy.TryReadInt64(out var microwattHours))
                {
                    return false;
                }

                joules = microwattHours * JoulesPerMicrowattHour;
                return true;
            }

            if (charge is null || !HasVoltageMinDesign || !charge.TryReadInt64(out var microampHours))
            {
                return false;
            }

            // µAh × V = µWh. The minimum design voltage gives a conservative energy, as upower does.
            joules = microampHours * _voltageMinDesign * JoulesPerMicrowattHour;
            return true;
        }

        private static SysFile? OpenNumber(string directory, string name, List<string> unreadable)
        {
            var file = SysFile.TryOpen(Path.Join(directory, name), 64);
            if (file is null || file.TryReadInt64(out _))
            {
                return file;
            }

            // Present but unreadable (EIO/ENODATA on some firmware): the hardware does not report it.
            unreadable.Add(name);
            file.Dispose();
            return null;
        }
    }
}

internal enum BatteryStatus : byte
{
    Unknown,
    Charging,
    Discharging,
    NotCharging,
    Full,
}
