using System.Globalization;
using Helm.Core.Sensors;
using Helm.Platform.Linux.IO;
using Helm.Platform.Linux.Sources;

namespace Helm.Platform.Linux.Providers;

/// <summary>Which hwmon chips a <see cref="HwmonProvider"/> instance reads.</summary>
internal enum HwmonChipSet : byte
{
    /// <summary>Everything except disk temperature chips; sampled every tick.</summary>
    General,

    /// <summary>
    /// NVMe and drivetemp disk temperatures, sampled every <see cref="HwmonProvider.StorageInterval"/>: each NVMe read is
    /// an admin command (Get Log Page) and disk temperatures change slowly.
    /// </summary>
    Storage,
}

/// <summary>
/// Temperatures, fans, voltages, currents, power, energy and fan duty cycles from the kernel's hwmon drivers
/// (<c>/sys/class/hwmon</c>). Sensors attach to the components the hardware belongs to: CPU packages, GPUs by
/// PCI address, disks by their stable disk key, thermal zones and mainboard chips.
/// </summary>
/// <remarks>
/// <para>
/// Ids are built from chip names and device paths, never from <c>hwmonN</c> numbers, which change between boots.
/// Every attribute stays open; a sample is one <c>pread</c> per attribute and allocates nothing.
/// </para>
/// <para>
/// Hotplug: the provider is registered even when no chip exists. Every <see cref="RescanInterval"/> it lists the class
/// directory (see <see cref="SysfsClassWatch"/>) and reports <see cref="SampleStatus.TopologyChanged"/> when chips came
/// or went. A chip that answered no read for <see cref="FailedSamplesBeforeRescan"/> samples is rediscovered at the
/// same cadence: a USB device unplugged and plugged back between two samples gets the same <c>hwmonN</c>, and the old
/// handles keep failing with ENODEV.
/// </para>
/// </remarks>
internal sealed class HwmonProvider : ISensorProvider
{
    /// <summary>Interval of the <see cref="HwmonChipSet.Storage"/> instance.</summary>
    public static readonly TimeSpan StorageInterval = TimeSpan.FromSeconds(10);

    /// <summary>How often the class directory is listed for added or removed chips.</summary>
    public static readonly TimeSpan RescanInterval = TimeSpan.FromSeconds(5);

    /// <summary>Consecutive samples in which a chip answered nothing before it is rediscovered.</summary>
    public const int FailedSamplesBeforeRescan = 3;

    private readonly LinuxPlatformOptions _options;
    private readonly DeviceLinkResolver _resolve;
    private readonly HwmonChipSet _set;
    private readonly SysfsClassWatch _watch;
    private Channel[] _channels = [];
    private ChipState[] _chips = [];

    public HwmonProvider(LinuxPlatformOptions options, DeviceLinkResolver? resolve = null,
        HwmonChipSet set = HwmonChipSet.General)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options;
        _resolve = resolve ?? SysfsLinks.Default;
        _set = set;
        _watch = new SysfsClassWatch(HwmonChips.ClassDirectory(options), RescanInterval);
    }

    public string Name => _set == HwmonChipSet.General ? "linux.hwmon" : "linux.hwmon.storage";

    public TimeSpan MinimumInterval => _set == HwmonChipSet.General ? TimeSpan.Zero : StorageInterval;

    public void Discover(ISensorRegistrar registrar)
    {
        ArgumentNullException.ThrowIfNull(registrar);
        Release();

        // Snapshot before the scan: a chip that appears in between is caught by the next rescan, not missed.
        _watch.Snapshot();
        var channels = new List<Channel>();
        var chips = new List<ChipState>();
        var opened = new List<IDisposable>();
        var names = new Names();
        var ids = new ComponentIdSet();
        try
        {
            var found = HwmonChips.Scan(_options, _resolve);
            if (found.Count == 0 && _set == HwmonChipSet.General)
            {
                registrar.AddDiagnostic("No hardware monitoring chips in " + HwmonChips.ClassDirectory(_options) +
                    " (no sensor drivers loaded, or running in a VM or container); temperatures, fans and voltages " +
                    "are not available. Chips that appear later are picked up.");
            }

            var cpuPackages = found.Any(static c => HwmonChips.Classify(c.Name) == HwmonChipClass.Cpu)
                ? CpuTopology.CountPackages(_options)
                : 1;
            var unreadable = new List<string>();
            foreach (var chip in found)
            {
                var placement = HwmonChips.Place(chip, cpuPackages);
                if (HwmonChips.IsStorage(placement.Class) != (_set == HwmonChipSet.Storage))
                {
                    continue;
                }

                var suspend = placement.Class == HwmonChipClass.Gpu && chip.DeviceDirectory is { } device
                    ? RuntimeSuspendProbe.TryOpen(device)
                    : null;
                if (suspend is not null)
                {
                    opened.Add(suspend);
                }

                // A suspended GPU is not probed (that could wake it); its attributes are trusted as they are.
                unreadable.Clear();
                var attributes = HwmonChips.OpenAttributes(chip, assumeReadable: suspend?.IsSuspended() == true,
                    unreadable);
                opened.AddRange(attributes.Select(static a => a.File));
                if (unreadable.Count > 0)
                {
                    registrar.AddDiagnostic($"hwmon {chip.Name} ({chip.DeviceName ?? SysfsLinks.LastSegment(chip.Directory)}): " +
                        $"{string.Join(", ", unreadable)} exist but do not read as a number; not offered.");
                }

                if (attributes.Count == 0)
                {
                    suspend?.Dispose();
                    continue;
                }

                var (chipClass, targets) = Declare(registrar, ids, chip, placement, _options.SysRoot);
                var roles = SelectRoles(chipClass, attributes, HwmonChips.IsAmdApu(chip, attributes));
                var cost = chipClass switch
                {
                    // drivetemp reads issue ATA/SCSI commands that spin up sleeping disks.
                    HwmonChipClass.DriveTemp => SensorCost.High,
                    // nvme reads fetch the SMART log page with an admin command on every read.
                    HwmonChipClass.Nvme => SensorCost.Medium,
                    _ => SensorCost.Low,
                };

                var chipIndex = chips.Count;
                chips.Add(new ChipState { Directory = chip.Directory, Suspend = suspend });

                for (var i = 0; i < attributes.Count; i++)
                {
                    var attribute = attributes[i];
                    var handles = new SensorHandle[targets.Length];
                    for (var t = 0; t < targets.Length; t++)
                    {
                        handles[t] = registrar.AddSensor(names.Sensor(targets[t], chip, attribute, roles[i], cost,
                            placement.Die));
                    }

                    channels.Add(new Channel
                    {
                        File = attribute.File,
                        Handles = handles,
                        Scale = HwmonChips.Scale(attribute.Type),
                        Chip = chipIndex,
                        OnDemand = cost == SensorCost.High,
                    });
                }
            }
        }
        catch
        {
            foreach (var handle in opened)
            {
                handle.Dispose();
            }

            throw;
        }

        _channels = [.. channels];
        _chips = [.. chips];
    }

    public SampleStatus Sample(SensorWriter writer, in SampleContext context)
    {
        var chips = _chips;

        // Topology first, from what earlier samples saw: nothing of this tick is read twice.
        if (_watch.IsDue(context) && !context.IsFirstSample && (_watch.HasChanged() || AnyChipDead(chips)))
        {
            return SampleStatus.TopologyChanged;
        }

        for (var i = 0; i < chips.Length; i++)
        {
            ref var chip = ref chips[i];
            chip.Skipped = chip.Suspend is { } probe && probe.IsSuspended();
            chip.Read = 0;
            chip.Failed = 0;
        }

        var read = 0;
        var failed = 0;
        foreach (ref var channel in _channels.AsSpan())
        {
            ref var chip = ref chips[channel.Chip];
            if (chip.Skipped || (channel.OnDemand && !AnyActive(writer, channel.Handles)))
            {
                continue;
            }

            if (!channel.File.TryReadInt64(out var raw))
            {
                chip.Failed++;
                failed++;
                continue;
            }

            var value = raw * channel.Scale;
            foreach (var handle in channel.Handles)
            {
                writer.Set(handle, value);
            }

            chip.Read++;
            read++;
        }

        foreach (ref var chip in chips.AsSpan())
        {
            chip.FailedSamples = chip.Read == 0 && chip.Failed > 0 ? chip.FailedSamples + 1 : 0;
        }

        if (failed == 0)
        {
            return SampleStatus.Ok;
        }

        // A chip that answers nothing may have been unplugged (USB sensors, eGPU, hot-removed disk). Only then is
        // the directory checked, so a healthy system does no extra work.
        foreach (ref var chip in chips.AsSpan())
        {
            if (chip.Read == 0 && chip.Failed > 0 && !Directory.Exists(chip.Directory))
            {
                return SampleStatus.TopologyChanged;
            }
        }

        return read == 0 ? SampleStatus.Failed : SampleStatus.Ok;
    }

    public void Dispose() => Release();

    /// <summary>
    /// Picks the sensors that get a well-known role. Each role goes to at most one sensor of a chip, so a
    /// component never has two "package temperatures".
    /// </summary>
    /// <param name="chipClass">The chip's class.</param>
    /// <param name="attributes">The chip's readable attributes.</param>
    /// <param name="isApu">
    /// An AMD APU (<see cref="HwmonChips.IsAmdApu"/>): its power is the whole SoC's, so it gets no GPU power role.
    /// </param>
    internal static SensorRole[] SelectRoles(HwmonChipClass chipClass, IReadOnlyList<HwmonAttribute> attributes,
        bool isApu = false)
    {
        var roles = new SensorRole[attributes.Count];
        switch (chipClass)
        {
            case HwmonChipClass.Cpu:
                // Tdie is the real die temperature; Tctl may carry a fan-curve offset (Threadripper, early Ryzen).
                Assign(roles, SensorRole.CpuPackageTemperature,
                    PickTemperature(attributes, "Tdie", "Tctl", "Package id"));
                break;
            case HwmonChipClass.Gpu:
                Assign(roles, SensorRole.GpuTemperature, PickTemperature(attributes, "edge"));
                if (!isApu)
                {
                    Assign(roles, SensorRole.GpuPower, First(attributes, HwmonChannelType.Power));
                }

                Assign(roles, SensorRole.GpuFanSpeed, First(attributes, HwmonChannelType.Fan));
                break;
            case HwmonChipClass.Nvme:
                Assign(roles, SensorRole.DiskTemperature, PickTemperature(attributes, "Composite"));
                break;
            case HwmonChipClass.DriveTemp:
                Assign(roles, SensorRole.DiskTemperature, PickTemperature(attributes));
                break;
        }

        return roles;
    }

    private static bool AnyChipDead(ChipState[] chips)
    {
        foreach (ref var chip in chips.AsSpan())
        {
            if (chip.FailedSamples >= FailedSamplesBeforeRescan)
            {
                return true;
            }
        }

        return false;
    }

    private void Release()
    {
        foreach (var channel in _channels)
        {
            channel.File.Dispose();
        }

        foreach (var chip in _chips)
        {
            chip.Suspend?.Dispose();
        }

        _channels = [];
        _chips = [];
    }

    private static bool AnyActive(SensorWriter writer, SensorHandle[] handles)
    {
        foreach (var handle in handles)
        {
            if (writer.IsActive(handle))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Declares the components the chip's sensors attach to and returns them.</summary>
    private static (HwmonChipClass Class, ComponentId[] Targets) Declare(ISensorRegistrar registrar,
        ComponentIdSet ids, HwmonChip chip, HwmonPlacement placement, string sysRoot)
    {
        switch (placement.Class)
        {
            case HwmonChipClass.Cpu:
                return (placement.Class,
                    [SharedComponents.DeclareCpuPackage(registrar, placement.Package)]);
            case HwmonChipClass.Gpu:
                return (placement.Class,
                    [SharedComponents.DeclareGpu(registrar, placement.Gpu, chip.DeviceDirectory!, chip.Name)]);
            case HwmonChipClass.Nvme or HwmonChipClass.DriveTemp when chip.DeviceDirectory is { } device:
                var disks = placement.Class == HwmonChipClass.Nvme
                    ? HwmonChips.NvmeDisks(device)
                    : HwmonChips.ScsiDisks(device);
                if (disks.Count > 0)
                {
                    // NVMe controllers and SCSI devices carry the model, as the disk source reads it.
                    var model = SysFile.ReadAllTextOrNull(Path.Join(device, "model"));
                    return (placement.Class,
                        [.. disks.Select(disk => SharedComponents.DeclareDisk(registrar, sysRoot, disk, model))]);
                }

                break;
            case HwmonChipClass.ThermalZone:
                return (placement.Class, [Declare(registrar, ids.Claim(ComponentIds.Other("thermal", placement.Key)),
                    ComponentKind.ThermalZone,
                    string.Create(CultureInfo.InvariantCulture, $"ACPI thermal zone {chip.Ordinal}"), chip,
                    placement.Key)]);
            case HwmonChipClass.Mainboard:
                return (placement.Class, [Declare(registrar,
                    ids.Claim(ComponentIds.Other("mainboard", placement.Key)), ComponentKind.Mainboard,
                    $"Mainboard ({chip.Name})", chip, placement.Key)]);
        }

        // Unknown chips, and disk chips whose block device could not be found.
        var key = placement.Key;
        return (HwmonChipClass.Other, [Declare(registrar, ids.Claim(ComponentIds.Other("hwmon", key)),
            ComponentKind.Other, chip.SameNameCount == 1 ? chip.Name : $"{chip.Name} ({chip.DeviceName ?? key})",
            chip, key)]);
    }

    private static ComponentId Declare(ISensorRegistrar registrar, ComponentId id, ComponentKind kind, string name,
        HwmonChip chip, string key)
    {
        var properties = new Dictionary<string, string>
        {
            [ComponentProperties.Key] = key,
            ["chip"] = chip.Name,
        };
        if (chip.DeviceName is { } device)
        {
            properties["device"] = device;
        }

        registrar.AddComponent(new ComponentInfo(id, kind, name, ComponentIds.System, properties));
        return id;
    }

    private static void Assign(SensorRole[] roles, SensorRole role, int index)
    {
        if (index >= 0)
        {
            roles[index] = role;
        }
    }

    /// <summary>
    /// The first temperature whose label matches a preference (in order; a preference matches labels starting with
    /// it), else the first temperature when the chip labels none of them (single-sensor chips). -1 if none.
    /// </summary>
    private static int PickTemperature(IReadOnlyList<HwmonAttribute> attributes, params ReadOnlySpan<string> preferred)
    {
        foreach (var label in preferred)
        {
            for (var i = 0; i < attributes.Count; i++)
            {
                if (attributes[i] is { Type: HwmonChannelType.Temperature, Label: { } actual } &&
                    actual.StartsWith(label, StringComparison.OrdinalIgnoreCase))
                {
                    return i;
                }
            }
        }

        var anyLabel = false;
        for (var i = 0; i < attributes.Count; i++)
        {
            anyLabel |= attributes[i] is { Type: HwmonChannelType.Temperature, Label: not null };
        }

        return anyLabel ? -1 : First(attributes, HwmonChannelType.Temperature);
    }

    private static int First(IReadOnlyList<HwmonAttribute> attributes, HwmonChannelType type)
    {
        for (var i = 0; i < attributes.Count; i++)
        {
            if (attributes[i].Type == type)
            {
                return i;
            }
        }

        return -1;
    }

    private struct Channel
    {
        public SysFile File;
        public SensorHandle[] Handles;
        public double Scale;
        public int Chip;
        public bool OnDemand;
    }

    private struct ChipState
    {
        public string Directory;
        public RuntimeSuspendProbe? Suspend;
        public bool Skipped;
        public int Read;
        public int Failed;

        /// <summary>Consecutive samples in which every read of the chip failed.</summary>
        public int FailedSamples;
    }

    /// <summary>
    /// Builds sensor keys and names, keeping ids unique within the provider and names unique within a component when
    /// several chips attach to the same component.
    /// </summary>
    private sealed class Names
    {
        private readonly HashSet<string> _ids = new(StringComparer.Ordinal);
        private readonly HashSet<(ComponentId, string)> _names = [];

        /// <param name="component">The component the sensor attaches to.</param>
        /// <param name="chip">The chip.</param>
        /// <param name="attribute">The attribute.</param>
        /// <param name="role">The role the chip would give it.</param>
        /// <param name="cost">The read cost.</param>
        /// <param name="die">Die of a multi-die CPU package; dies after the first get a suffix.</param>
        public SensorInfo Sensor(ComponentId component, HwmonChip chip, HwmonAttribute attribute, SensorRole role,
            SensorCost cost, int die)
        {
            var index = attribute.Index.ToString(CultureInfo.InvariantCulture);
            // Fans and pwm outputs are numbered by header; other channels are best known by their label.
            var keyPart = attribute.Type is HwmonChannelType.Fan or HwmonChannelType.Pwm || attribute.Label is null
                ? index
                : ComponentIds.Sanitize(attribute.Label);
            var name = attribute.Label ?? DefaultName(attribute.Type, index);
            if (die > 0)
            {
                keyPart = string.Create(CultureInfo.InvariantCulture, $"{keyPart}-die{die}");
                name = string.Create(CultureInfo.InvariantCulture, $"{name} (die {die})");
            }

            var key = Unique(_ids, component.Value + "/", KeyPrefix(attribute.Type) + "/" + keyPart,
                "-" + ComponentIds.Sanitize(chip.DeviceName ?? chip.Name));

            if (!_names.Add((component, name)))
            {
                var candidate = $"{name} ({chip.Name})";
                for (var n = 2; !_names.Add((component, candidate)); n++)
                {
                    candidate = string.Create(CultureInfo.InvariantCulture, $"{name} ({chip.Name} {n})");
                }

                name = candidate;
            }

            // Several chips on one component may propose the same role; the sampler keeps the first one per component.
            return new SensorInfo(component, key, name, Kind(attribute.Type), role, cost);
        }

        private static string Unique(HashSet<string> taken, string scope, string key, string suffix)
        {
            if (taken.Add(scope + key))
            {
                return key;
            }

            var candidate = key + suffix;
            for (var n = 2; !taken.Add(scope + candidate); n++)
            {
                candidate = string.Create(CultureInfo.InvariantCulture, $"{key}{suffix}-{n}");
            }

            return candidate;
        }

        private static string KeyPrefix(HwmonChannelType type) => type switch
        {
            HwmonChannelType.Temperature => "temp",
            HwmonChannelType.Fan => "fan",
            HwmonChannelType.Voltage => "voltage",
            HwmonChannelType.Current => "current",
            HwmonChannelType.Power => "power",
            HwmonChannelType.Energy => "energy",
            HwmonChannelType.Pwm => "pwm",
            _ => throw new ArgumentOutOfRangeException(nameof(type), type, null),
        };

        private static string DefaultName(HwmonChannelType type, string index) => type switch
        {
            HwmonChannelType.Temperature => "Temperature " + index,
            HwmonChannelType.Fan => "Fan " + index,
            HwmonChannelType.Voltage => "Voltage " + index,
            HwmonChannelType.Current => "Current " + index,
            HwmonChannelType.Power => "Power " + index,
            HwmonChannelType.Energy => "Energy " + index,
            HwmonChannelType.Pwm => "Fan control " + index,
            _ => throw new ArgumentOutOfRangeException(nameof(type), type, null),
        };

        private static SensorKind Kind(HwmonChannelType type) => type switch
        {
            HwmonChannelType.Temperature => SensorKind.Temperature,
            HwmonChannelType.Fan => SensorKind.FanSpeed,
            HwmonChannelType.Voltage => SensorKind.Voltage,
            HwmonChannelType.Current => SensorKind.Current,
            HwmonChannelType.Power => SensorKind.Power,
            HwmonChannelType.Energy => SensorKind.Energy,
            HwmonChannelType.Pwm => SensorKind.FanControl,
            _ => throw new ArgumentOutOfRangeException(nameof(type), type, null),
        };
    }
}
