using System.Runtime.Versioning;
using Helm.Core.Sensors;
using static Helm.Platform.Windows.Interop.NativeMethods;

namespace Helm.Platform.Windows.Providers;

/// <summary>
/// The system's composite battery from <c>CallNtPowerInformation(SystemBatteryState)</c>: charge level, power flow,
/// remaining and full energy, and the OS's runtime estimate.
/// </summary>
/// <remarks>
/// <para>
/// Registered whether or not a battery is present: a USB UPS or a hot-swapped battery can appear at any time. Without a
/// battery the provider declares nothing and costs one <c>CallNtPowerInformation</c> per <see cref="MinimumInterval"/>;
/// when presence changes it reports a topology change.
/// </para>
/// <para>
/// Units: <c>SYSTEM_BATTERY_STATE</c> carries capacities in mWh and the rate in mW, unless a battery reports
/// <c>BATTERY_CAPACITY_RELATIVE</c> (typical for HID UPSs through hidbatt), whose capacities and rate are unitless. The
/// composite state cannot tell the two apart, so discovery asks every battery device (<c>GUID_DEVICE_BATTERY</c>,
/// <c>IOCTL_BATTERY_QUERY_INFORMATION</c>, no elevation) and declares energy and power only when none is relative.
/// (No battery or UPS on the development machine: the relative case is unit-tested only.)
/// </para>
/// </remarks>
[SupportedOSPlatform("windows")]
internal sealed class BatteryProvider : ISensorProvider
{
    private static readonly ComponentId Component = ComponentIds.Battery("0");

    private SensorHandle _level;
    private SensorHandle _power;
    private SensorHandle _remaining;
    private SensorHandle _full;
    private SensorHandle _timeRemaining;
    private bool _present;
    private bool _relative;

    public string Name => "windows.battery";

    public TimeSpan MinimumInterval => TimeSpan.FromSeconds(5);

    /// <summary>Why this provider cannot work here, or null when it can (also without a battery: see the remarks).</summary>
    public static string? Probe() =>
        TryRead(out _) ? null : "windows.battery: CallNtPowerInformation(SystemBatteryState) failed.";

    /// <summary>Whether the composite battery reports a battery; null when the query fails.</summary>
    internal static bool? IsPresent() => TryRead(out var state) ? state.BatteryPresent != 0 : null;

    public void Discover(ISensorRegistrar registrar)
    {
        ArgumentNullException.ThrowIfNull(registrar);
        _level = _power = _remaining = _full = _timeRemaining = default;
        _relative = false;
        _present = TryRead(out var state) && state.BatteryPresent != 0;
        if (!_present)
        {
            registrar.AddDiagnostic("No battery or UPS present; checked every 5 s.");
            return;
        }

        var units = BatteryDevices.QueryUnits();
        _relative = units == BatteryUnits.Relative;

        registrar.AddComponent(new ComponentInfo(Component, ComponentKind.Battery, "Battery", ComponentIds.System));
        _level = registrar.AddSensor(new SensorInfo(Component, "level", "Charge", SensorKind.Level,
            SensorRole.BatteryLevel));
        if (_relative)
        {
            registrar.AddDiagnostic("A battery reports relative capacity (typical for a USB UPS): energy and power are " +
                "not in mWh and mW, so they are not shown.");
        }
        else
        {
            if (units == BatteryUnits.Unknown)
            {
                registrar.AddDiagnostic("The battery devices did not report their capacity units; energy and power " +
                    "assume the documented mWh and mW.");
            }

            _power = registrar.AddSensor(new SensorInfo(Component, "power", "Power", SensorKind.Power,
                SensorRole.BatteryPower));
            _remaining = registrar.AddSensor(new SensorInfo(Component, "remaining", "Remaining energy",
                SensorKind.Energy));
            _full = registrar.AddSensor(new SensorInfo(Component, "full", "Full charge energy", SensorKind.Energy));
        }

        _timeRemaining = registrar.AddSensor(new SensorInfo(Component, "time-remaining", "Time remaining",
            SensorKind.Duration, SensorRole.BatteryTimeRemaining));
    }

    public SampleStatus Sample(SensorWriter writer, in SampleContext context)
    {
        if (!TryRead(out var state))
        {
            return SampleStatus.Failed;
        }

        if ((state.BatteryPresent != 0) != _present)
        {
            return SampleStatus.TopologyChanged;
        }

        if (!_present)
        {
            return SampleStatus.Ok;
        }

        var reading = BatteryMath.Convert(state, _relative);
        writer.Set(_level, reading.LevelPercent);
        SetIfDeclared(writer, _power, reading.PowerWatts);
        SetIfDeclared(writer, _remaining, reading.RemainingJoules);
        SetIfDeclared(writer, _full, reading.FullJoules);
        writer.Set(_timeRemaining, reading.TimeRemainingSeconds);
        return SampleStatus.Ok;
    }

    public void Dispose()
    {
        // Holds no OS handles.
    }

    private static void SetIfDeclared(SensorWriter writer, SensorHandle handle, double value)
    {
        if (handle.IsValid)
        {
            writer.Set(handle, value);
        }
    }

    private static unsafe bool TryRead(out SystemBatteryState state)
    {
        SystemBatteryState result;
        var status = CallNtPowerInformationBattery(PowerInformationSystemBatteryState, null, 0, &result,
            (uint)sizeof(SystemBatteryState));
        state = result;
        return status >= 0;
    }
}

/// <summary>What the battery devices say about their capacity units.</summary>
internal enum BatteryUnits : byte
{
    /// <summary>No battery device answered.</summary>
    Unknown,

    /// <summary>Every battery that answered reports mWh.</summary>
    Absolute,

    /// <summary>At least one battery reports <c>BATTERY_CAPACITY_RELATIVE</c>.</summary>
    Relative,
}

/// <summary>Reads <c>BATTERY_INFORMATION.Capabilities</c> of every battery device (discovery only).</summary>
[SupportedOSPlatform("windows")]
internal static unsafe class BatteryDevices
{
    public static BatteryUnits QueryUnits()
    {
        var units = BatteryUnits.Unknown;
        foreach (var path in ListInterfaces())
        {
            if (TryReadCapabilities(path, out var capabilities))
            {
                if ((capabilities & BatteryCapacityRelative) != 0)
                {
                    return BatteryUnits.Relative;
                }

                units = BatteryUnits.Absolute;
            }
        }

        return units;
    }

    /// <summary>Paths of the present battery device interfaces.</summary>
    internal static List<string> ListInterfaces()
    {
        var paths = new List<string>();
        var guid = GuidDeviceBattery;
        for (var attempt = 0; attempt < 4; attempt++)
        {
            uint length = 0;
            if (CmGetDeviceInterfaceListSize(&length, &guid, null, CmGetDeviceInterfaceListPresent) != CrSuccess ||
                length <= 1)
            {
                return paths;
            }

            var buffer = new char[length];
            uint status;
            fixed (char* pointer = buffer)
            {
                status = CmGetDeviceInterfaceList(&guid, null, pointer, length, CmGetDeviceInterfaceListPresent);
            }

            if (status == CrBufferSmall)
            {
                continue; // A battery arrived between the two calls.
            }

            if (status == CrSuccess)
            {
                MultiString.Split(buffer, paths);
            }

            return paths;
        }

        return paths;
    }

    private static bool TryReadCapabilities(string path, out uint capabilities)
    {
        capabilities = 0;
        var handle = OpenDeviceHandle(path, GenericRead, FileShareRead | FileShareWrite, 0, OpenExisting, 0, 0);
        if (handle == InvalidHandleValue)
        {
            return false;
        }

        try
        {
            uint wait = 0;
            uint tag = 0;
            uint returned = 0;
            if (!DeviceIoControlRaw(handle, IoctlBatteryQueryTag, &wait, sizeof(uint), &tag, sizeof(uint), &returned,
                    0) || tag == 0)
            {
                return false; // No battery in this slot.
            }

            var query = new BatteryQueryInformation { BatteryTag = tag, InformationLevel = BatteryInformationLevel };
            BatteryInformation information;
            if (!DeviceIoControlRaw(handle, IoctlBatteryQueryInformation, &query,
                    (uint)sizeof(BatteryQueryInformation), &information, (uint)sizeof(BatteryInformation), &returned,
                    0) || returned < (uint)sizeof(BatteryInformation))
            {
                return false;
            }

            capabilities = information.Capabilities;
            return true;
        }
        finally
        {
            _ = CloseDeviceHandle(handle);
        }
    }
}

/// <summary>Double-null-terminated string lists (<c>PZZWSTR</c>). Pure, so testable on any OS.</summary>
internal static class MultiString
{
    /// <summary>Appends each string of the list; stops at the empty string that ends it.</summary>
    public static void Split(ReadOnlySpan<char> buffer, List<string> target)
    {
        ArgumentNullException.ThrowIfNull(target);
        while (buffer.IndexOf('\0') is var end and > 0)
        {
            target.Add(buffer[..end].ToString());
            buffer = buffer[(end + 1)..];
        }
    }
}

/// <summary>Battery values in canonical units; NaN where the OS reports "unknown".</summary>
internal readonly record struct BatteryReading(
    double LevelPercent,
    double PowerWatts,
    double RemainingJoules,
    double FullJoules,
    double TimeRemainingSeconds);

/// <summary>Converts <c>SYSTEM_BATTERY_STATE</c> to canonical units. Pure, so testable without a battery.</summary>
internal static class BatteryMath
{
    /// <summary><c>BATTERY_UNKNOWN_RATE</c> (batclass.h).</summary>
    public const int UnknownRate = unchecked((int)0x80000000);

    /// <summary><c>BATTERY_UNKNOWN_TIME</c>; also used for <c>BATTERY_UNKNOWN_CAPACITY</c>.</summary>
    public const uint Unknown = 0xFFFFFFFF;

    private const double JoulesPerMilliwattHour = 3.6;

    /// <param name="state">The composite battery state.</param>
    /// <param name="relativeCapacity">
    /// A battery reports <c>BATTERY_CAPACITY_RELATIVE</c>: capacities and rate are unitless, so only their ratio (the
    /// level) means something; energy and power are unavailable.
    /// </param>
    public static BatteryReading Convert(in SystemBatteryState state, bool relativeCapacity = false)
    {
        var fullUnits = Capacity(state.MaxCapacity);
        var remainingUnits = Capacity(state.RemainingCapacity);
        var level = fullUnits > 0 && double.IsFinite(remainingUnits)
            ? Math.Clamp(100.0 * remainingUnits / fullUnits, 0, 100)
            : double.NaN;
        var power = relativeCapacity || state.Rate == UnknownRate ? double.NaN : state.Rate / 1000.0;
        var full = relativeCapacity ? double.NaN : fullUnits * JoulesPerMilliwattHour;
        var remaining = relativeCapacity ? double.NaN : remainingUnits * JoulesPerMilliwattHour;

        // The estimate is only meaningful while running on the battery.
        var time = state.Discharging != 0 && state.AcOnLine == 0 && state.EstimatedTime != Unknown &&
            state.EstimatedTime != 0
                ? state.EstimatedTime
                : double.NaN;
        return new BatteryReading(level, power, remaining, full, time);
    }

    private static double Capacity(uint value) => value == Unknown ? double.NaN : value;
}
