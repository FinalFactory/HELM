using System.Globalization;
using System.Runtime.Versioning;
using Helm.Core.Sensors;

namespace Helm.Platform.Windows.Providers.Emi;

/// <summary>
/// CPU package and per-core power from the Windows Energy Meter Interface (EMI): the in-box processor power management
/// driver exposes the CPU's RAPL energy counters as <c>GUID_DEVICE_ENERGY_METER</c> devices, readable without a
/// third-party driver and without elevation.
/// </summary>
/// <remarks>
/// <para>
/// Each meter reports cumulative energy in picowatt-hours with its own 100 ns timestamp; power is the energy delta over
/// that timestamp delta (<see cref="EnergyMeterRate"/>). On the Ryzen 9 9950X3D every physical core has one meter with a
/// <c>RAPL_Package0_Core{k}_CORE</c> channel, and core 0's meter also carries <c>RAPL_Package0_PKG</c>.
/// </para>
/// <para>
/// Mapping: <c>RAPL_Package{n}_PKG</c> becomes <c>cpu/{n}/power</c> (<see cref="SensorRole.CpuPackagePower"/>) plus the
/// cumulative <c>cpu/{n}/energy</c>; <c>RAPL_Package{n}_Core{k}_CORE</c> becomes <c>cpu/{n}/physical-core/{k}/power</c>.
/// RAPL numbers physical cores, while <c>core/{i}/…</c> on a package is keyed by logical processor, so core power gets
/// its own key prefix instead of landing on the wrong SMT thread. Any other channel (DRAM, platform, vendor meters) gets
/// its own <c>energy-meter/{name}</c> component with power and energy.
/// </para>
/// <para>
/// Cost: one <c>DeviceIoControl</c> per meter that is read; the handles stay open. On the development machine a read
/// takes 30 us to 1.6 ms of wall time, varying by core and load, of which only 30-70 us are CPU time of the calling
/// thread (QueryThreadCycleTime); presumably the driver reads the counter on the metered core and waits for it. Reading
/// all 16 core meters took up to 11 ms per tick, so per-core power is <see cref="SensorCost.High"/> (on demand) and by
/// default only the package meter is read.
/// CPUs are not hot-plugged, so the provider never reports a topology change; a meter that stops answering leaves its
/// channels unavailable.
/// </para>
/// </remarks>
[SupportedOSPlatform("windows")]
internal sealed class EnergyMeterProvider : ISensorProvider
{
    private Meter[] _meters = [];

    public string Name => "windows.emi";

    public TimeSpan MinimumInterval => TimeSpan.Zero;

    /// <summary>Why this provider cannot work here, or null when it can.</summary>
    public static string? Probe() => EnergyMeterDevice.ListPresent().Count == 0
        ? "windows.emi: no energy meter devices (GUID_DEVICE_ENERGY_METER) are present."
        : null;

    public void Discover(ISensorRegistrar registrar)
    {
        ArgumentNullException.ThrowIfNull(registrar);
        Close();

        var meters = new List<Meter>();
        foreach (var path in EnergyMeterDevice.ListPresent())
        {
            var device = EnergyMeterDevice.TryOpen(path, out var error);
            if (device is null)
            {
                registrar.AddDiagnostic($"Energy meter {path}: {error}.");
                continue;
            }

            meters.Add(new Meter(device));
        }

        _meters = [.. meters];
        if (_meters.Length == 0)
        {
            registrar.AddDiagnostic("No energy meter could be opened.");
            return;
        }

        // Declared in a stable order (packages, then cores by index, then the rest by name), whatever order the
        // configuration manager lists the meters in.
        var channels = new List<ChannelRef>();
        for (var m = 0; m < _meters.Length; m++)
        {
            var list = _meters[m].Device.Metadata.Channels;
            for (var c = 0; c < list.Count; c++)
            {
                channels.Add(new ChannelRef(m, c, list[c], EnergyChannelName.Parse(list[c].Name)));
            }
        }

        channels.Sort(static (a, b) => Compare(a, b));

        var components = new HashSet<ComponentId>();
        var sensors = new HashSet<string>(StringComparer.Ordinal);
        foreach (var channel in channels)
        {
            if (!channel.Channel.IsPicowattHours)
            {
                registrar.AddDiagnostic($"Energy meter channel '{channel.Channel.Name}' reports unknown unit " +
                    $"{channel.Channel.Unit}; not shown.");
                continue;
            }

            if (string.IsNullOrWhiteSpace(channel.Channel.Name))
            {
                registrar.AddDiagnostic("An energy meter channel has no name; not shown.");
                continue;
            }

            Declare(registrar, channel, components, sensors);
        }
    }

    public SampleStatus Sample(SensorWriter writer, in SampleContext context)
    {
        var anyRead = false;
        var anyNeeded = false;
        foreach (var meter in _meters)
        {
            // Per-core meters are on demand (a read can take up to ~1.6 ms, see the remarks); the package meter is
            // always read.
            if (!meter.IsNeeded(writer))
            {
                meter.Skipped = true;
                continue;
            }

            anyNeeded = true;

            // A meter that fails keeps its previous reading: the next delta spans the gap and is still the true average
            // over it, because both ends carry the meter's own timestamps. A meter that was skipped (not requested)
            // starts over instead, so its first value is not an average over the whole time nobody asked.
            if (!meter.Device.TryMeasure())
            {
                continue;
            }

            anyRead = true;
            var reset = context.IsFirstSample || meter.Skipped;
            meter.Skipped = false;
            var measurements = meter.Device.Measurements;
            for (var c = 0; c < measurements.Length; c++)
            {
                var watts = meter.Rates[c].Update(measurements[c].AbsoluteEnergy, measurements[c].AbsoluteTime, reset);
                if (meter.Power[c].IsValid)
                {
                    writer.Set(meter.Power[c], watts);
                }

                if (meter.Energy[c].IsValid)
                {
                    writer.Set(meter.Energy[c], EnergyMeterMath.ToJoules(measurements[c].AbsoluteEnergy));
                }
            }
        }

        return anyRead || !anyNeeded ? SampleStatus.Ok : SampleStatus.Failed;
    }

    public void Dispose() => Close();

    private void Declare(ISensorRegistrar registrar, ChannelRef channel, HashSet<ComponentId> components,
        HashSet<string> sensors)
    {
        var meter = _meters[channel.Meter];
        var name = channel.Name;
        ComponentId component;
        string powerKey;
        string powerName;
        string? energyKey = null;
        var role = SensorRole.None;
        switch (name.Kind)
        {
            case EnergyChannelKind.Package:
                component = DeclarePackage(registrar, name.Package, components);
                powerKey = "power";
                powerName = "Package power";
                energyKey = "energy";
                role = SensorRole.CpuPackagePower;
                break;
            case EnergyChannelKind.Core:
                component = DeclarePackage(registrar, name.Package, components);
                powerKey = string.Create(CultureInfo.InvariantCulture, $"physical-core/{name.Core}/power");
                powerName = string.Create(CultureInfo.InvariantCulture, $"Physical core {name.Core} power");
                break;
            default:
                component = ComponentIds.Other("energy-meter", channel.Channel.Name);
                if (components.Add(component))
                {
                    var metadata = meter.Device.Metadata;
                    var properties = new Dictionary<string, string> { [ComponentProperties.Key] = channel.Channel.Name };
                    if (metadata.Oem.Length > 0)
                    {
                        properties[ComponentProperties.Vendor] = metadata.Oem;
                    }

                    if (metadata.Model.Length > 0)
                    {
                        properties[ComponentProperties.Model] = metadata.Model;
                    }

                    registrar.AddComponent(new ComponentInfo(component, ComponentKind.Other, channel.Channel.Name,
                        ComponentIds.System, properties));
                }

                powerKey = "power";
                powerName = "Power";
                energyKey = "energy";
                break;
        }

        if (!sensors.Add(SensorId.Create(component, powerKey).Value))
        {
            // Two meters with one channel name (a firmware quirk): the first one's values are shown.
            registrar.AddDiagnostic($"Energy meter channel '{channel.Channel.Name}' appears twice; only the first " +
                "is shown.");
            return;
        }

        meter.Power[channel.Index] = registrar.AddSensor(new SensorInfo(component, powerKey, powerName,
            SensorKind.Power, role, name.Kind == EnergyChannelKind.Core ? SensorCost.High : SensorCost.Low));
        if (energyKey is not null && sensors.Add(SensorId.Create(component, energyKey).Value))
        {
            meter.Energy[channel.Index] = registrar.AddSensor(new SensorInfo(component, energyKey,
                name.Kind == EnergyChannelKind.Package ? "Package energy" : "Energy", SensorKind.Energy));
        }
    }

    /// <summary>
    /// Declares <c>cpu</c> and <c>cpu/{n}</c> as references: the CPU source describes them (model name, cores), and
    /// its declarations win regardless of provider order.
    /// </summary>
    private static ComponentId DeclarePackage(ISensorRegistrar registrar, int package, HashSet<ComponentId> components)
    {
        var id = ComponentIds.CpuPackage(package);
        if (components.Add(ComponentIds.Cpu))
        {
            registrar.AddComponent(new ComponentInfo(ComponentIds.Cpu, ComponentKind.Cpu, "CPU", ComponentIds.System)
            {
                IsReference = true,
            });
        }

        if (components.Add(id))
        {
            registrar.AddComponent(new ComponentInfo(id, ComponentKind.CpuPackage,
                string.Create(CultureInfo.InvariantCulture, $"CPU package {package}"), ComponentIds.Cpu)
            {
                IsReference = true,
            });
        }

        return id;
    }

    private static int Compare(in ChannelRef a, in ChannelRef b)
    {
        var order = Rank(a.Name.Kind).CompareTo(Rank(b.Name.Kind));
        if (order != 0)
        {
            return order;
        }

        order = a.Name.Package.CompareTo(b.Name.Package);
        if (order == 0)
        {
            order = a.Name.Core.CompareTo(b.Name.Core);
        }

        return order != 0 ? order : string.CompareOrdinal(a.Channel.Name, b.Channel.Name);

        static int Rank(EnergyChannelKind kind) => kind switch
        {
            EnergyChannelKind.Package => 0,
            EnergyChannelKind.Core => 1,
            _ => 2,
        };
    }

    private void Close()
    {
        foreach (var meter in _meters)
        {
            meter.Device.Dispose();
        }

        _meters = [];
    }

    private readonly record struct ChannelRef(int Meter, int Index, EnergyMeterChannel Channel, EnergyChannelName Name);

    /// <summary>One open meter and the per-channel state, indexed like its measurements.</summary>
    private sealed class Meter(EnergyMeterDevice device)
    {
        public EnergyMeterDevice Device { get; } = device;
        public SensorHandle[] Power { get; } = new SensorHandle[device.Metadata.Channels.Count];
        public SensorHandle[] Energy { get; } = new SensorHandle[device.Metadata.Channels.Count];
        public EnergyMeterRate[] Rates { get; } = new EnergyMeterRate[device.Metadata.Channels.Count];

        /// <summary>The previous sample did not read this meter, so its rates must start over.</summary>
        public bool Skipped { get; set; }

        /// <summary>Whether any declared sensor of this meter is sampled now.</summary>
        public bool IsNeeded(SensorWriter writer)
        {
            for (var c = 0; c < Power.Length; c++)
            {
                if ((Power[c].IsValid && writer.IsActive(Power[c])) || (Energy[c].IsValid && writer.IsActive(Energy[c])))
                {
                    return true;
                }
            }

            return false;
        }
    }
}
