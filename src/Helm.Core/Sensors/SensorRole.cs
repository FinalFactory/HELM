namespace Helm.Core.Sensors;

/// <summary>
/// Well-known meaning of a sensor that platform-independent code (vitals strip, alerts, history defaults)
/// looks up without knowing which backend produced it. Platform-specific sensors use <see cref="None"/>
/// and are still fully usable through their <see cref="SensorDescriptor"/>.
/// </summary>
/// <remarks>
/// "Total" roles are the one aggregate per system; the others exist once per component instance
/// (per core, per disk, per interface, per GPU). Append new members only: values are persisted.
/// </remarks>
public enum SensorRole : ushort
{
    None = 0,

    CpuTotalUtilization = 1,
    CpuCoreUtilization = 2,
    CpuAverageClock = 3,
    CpuCoreClock = 4,
    CpuPackageTemperature = 5,
    CpuPackagePower = 6,

    MemoryTotal = 20,
    MemoryUsed = 21,
    MemoryAvailable = 22,
    SwapTotal = 23,
    SwapUsed = 24,
    CommitTotal = 25,
    CommitLimit = 26,
    MemoryUtilization = 27,

    DiskTotalReadRate = 40,
    DiskTotalWriteRate = 41,
    DiskReadRate = 42,
    DiskWriteRate = 43,
    DiskActiveTime = 44,
    DiskTemperature = 45,

    NetworkTotalReceiveRate = 60,
    NetworkTotalSendRate = 61,
    NetworkReceiveRate = 62,
    NetworkSendRate = 63,

    GpuUtilization = 80,
    GpuMemoryUsed = 81,
    GpuMemoryTotal = 82,
    GpuTemperature = 83,
    GpuPower = 84,
    GpuCoreClock = 85,

    /// <summary>Measured GPU fan speed in RPM (<see cref="SensorKind.FanSpeed"/>).</summary>
    GpuFanSpeed = 86,

    /// <summary>GPU fan duty or target in percent (<see cref="SensorKind.FanControl"/>), when no RPM is measured.</summary>
    GpuFanControl = 87,

    BatteryLevel = 100,
    BatteryPower = 101,
    BatteryTimeRemaining = 102,
}

public static class SensorRoleExtensions
{
    /// <summary>
    /// True for roles that exist once per instance inside one component rather than once per component: per-core
    /// sensors all live on their package (<c>cpu/0/core/{n}/…</c>). The sampler's one-role-per-component rule skips them.
    /// </summary>
    public static bool IsPerInstance(this SensorRole role) => role is SensorRole.CpuCoreUtilization or SensorRole.CpuCoreClock;
}
