namespace Helm.Core.Sensors;

/// <summary>
/// How expensive a sensor is to keep sampling. The engine samples <see cref="Low"/> and <see cref="Medium"/>
/// sensors by default and <see cref="High"/> sensors only while someone requests them
/// (see <see cref="SensorSampler.Request"/>).
/// </summary>
public enum SensorCost : byte
{
    /// <summary>Reading is a memory copy or a cheap syscall.</summary>
    Low,

    /// <summary>Noticeable but acceptable in the background (parsing a larger file, a PDH query).</summary>
    Medium,

    /// <summary>Wakes devices, needs elevation, or costs real CPU. On demand only.</summary>
    High,
}
