using System.Runtime.Versioning;
using Helm.Core.Sensors;
using Helm.Platform.MacOS.Interop;

namespace Helm.Platform.MacOS.Power;

/// <summary>
/// The system thermal pressure level that macOS publishes through notify(3) under
/// <c>kOSThermalNotificationPressureLevelName</c> (<c>"com.apple.system.thermalpressurelevel"</c>, Libc
/// <c>libkern/OSThermalNotification.h</c>). Public, unprivileged, and the same signal the OS uses to throttle; the
/// read is a shared-memory lookup, so it is sampled every tick.
/// </summary>
/// <remarks>
/// Sensor <c>system/macos/thermal-pressure</c>, kind <see cref="SensorKind.Count"/>, values of
/// <c>OSThermalPressureLevel</c> on macOS:
/// <list type="bullet">
/// <item><description>0 Nominal: no thermal constraint.</description></item>
/// <item><description>1 Moderate: the system is warm; background work may be deferred.</description></item>
/// <item><description>2 Heavy: performance is reduced to cool down (CPU/GPU clocks limited).</description></item>
/// <item><description>3 Trapping: severe throttling; the system is close to its thermal limit.</description></item>
/// <item><description>4 Sleeping: the system is about to sleep to protect the hardware.</description></item>
/// </list>
/// (iOS uses a different numbering, 0/10/20/…; this provider is registered on macOS only.)
/// </remarks>
[SupportedOSPlatform("macos")]
internal sealed unsafe class MacThermalPressureProvider : ISensorProvider
{
    /// <summary>Highest defined level (<c>kOSThermalPressureLevelSleeping</c> on macOS).</summary>
    public const ulong MaxLevel = 4;

    private readonly string _hostName;
    private int _token;
    private bool _registered;
    private SensorHandle _level;

    private MacThermalPressureProvider(int token, string hostName)
    {
        _token = token;
        _registered = true;
        _hostName = hostName;
    }

    public string Name => "macos.thermal-pressure";

    public TimeSpan MinimumInterval => TimeSpan.Zero;

    /// <summary>Registers with notifyd. Null when the registration is refused.</summary>
    public static MacThermalPressureProvider? TryCreate(string hostName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(hostName);
        int token = 0;
        fixed (byte* name = "com.apple.system.thermalpressurelevel\0"u8)
        {
            if (NativeMethods.NotifyRegisterCheck(name, &token) != NativeMethods.NotifyStatusOk)
            {
                return null;
            }
        }

        return new MacThermalPressureProvider(token, hostName);
    }

    public void Discover(ISensorRegistrar registrar)
    {
        ArgumentNullException.ThrowIfNull(registrar);
        registrar.AddComponent(new ComponentInfo(ComponentIds.System, ComponentKind.System, _hostName));
        _level = registrar.AddSensor(new SensorInfo(ComponentIds.System, "macos/thermal-pressure", "Thermal pressure",
            SensorKind.Count));
    }

    public SampleStatus Sample(SensorWriter writer, in SampleContext context)
    {
        ObjectDisposedException.ThrowIf(!_registered, this);
        ulong state = 0;
        if (NativeMethods.NotifyGetState(_token, &state) != NativeMethods.NotifyStatusOk)
        {
            return SampleStatus.Failed;
        }

        // A value outside the documented range would be a new level we cannot name: report it as unavailable.
        if (state <= MaxLevel)
        {
            writer.Set(_level, state);
        }

        return SampleStatus.Ok;
    }

    public void Dispose()
    {
        if (_registered)
        {
            _ = NativeMethods.NotifyCancel(_token); // Nothing to do if notifyd already dropped it.
            _registered = false;
            _token = 0;
        }
    }
}
