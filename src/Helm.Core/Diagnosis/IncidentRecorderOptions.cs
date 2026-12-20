using Helm.Core.Processes;

namespace Helm.Core.Diagnosis;

/// <summary>Configuration of an <see cref="IncidentRecorder"/>.</summary>
public sealed class IncidentRecorderOptions
{
    /// <summary>Default size of the incident file cap.</summary>
    public const long DefaultMaxFileBytes = 1L << 20;

    /// <summary>How much data before a trigger an incident looks at (spec section 12: about 30 s).</summary>
    public TimeSpan Window { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// The fastest expected sampling interval. The frame ring holds <see cref="Window"/> divided by this (plus one)
    /// frames; ticks that come faster (a manual "sample now") shorten the time the ring reaches back.
    /// </summary>
    public TimeSpan ExpectedInterval { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>Source of the busiest applications around a moment; null when per-process history is off.</summary>
    public IProcessHistory? ProcessHistory { get; init; }

    /// <summary>Finds hung windows (platform feature); null when the platform has none.</summary>
    public IHangDetector? HangDetector { get; init; }

    /// <summary>Whether hung windows are watched (diagnosis tracing is not off).</summary>
    public bool HangDetection { get; init; } = true;

    /// <summary>A window that does not answer for this long becomes an incident (default 500 ms).</summary>
    public TimeSpan HangThreshold { get; init; } = TimeSpan.FromMilliseconds(500);

    /// <summary>Default of <see cref="HangPollInterval"/>.</summary>
    public static readonly TimeSpan DefaultHangPollInterval = TimeSpan.FromSeconds(1);

    /// <summary>Default of <see cref="BackgroundHangPollInterval"/>.</summary>
    public static readonly TimeSpan DefaultBackgroundHangPollInterval = TimeSpan.FromSeconds(5);

    /// <summary>
    /// How often hung windows are polled while a HELM window is visible (<see cref="Interactive"/>). Windows reports a
    /// window as hung only after it has not answered for about 5 s (<see cref="IHangDetector.DetectionDelay"/>), so
    /// polling faster than about once a second finds nothing sooner; it only refines when a hang ends. Measured on
    /// Windows (2026-10-10): every 250 ms cost 0.37 % of one core, most of the background collector's CPU.
    /// </summary>
    public TimeSpan HangPollInterval { get; init; } = DefaultHangPollInterval;

    /// <summary>
    /// How often hung windows are polled while no HELM window is visible: about the detection delay, so no hang that
    /// lasts long enough to be reported is missed, at a fifth of the interactive cost.
    /// </summary>
    public TimeSpan BackgroundHangPollInterval { get; init; } = DefaultBackgroundHangPollInterval;

    /// <summary>Whether a HELM window is visible at start (<see cref="HangPollInterval"/>), see <see cref="IncidentRecorder.SetInteractive"/>.</summary>
    public bool Interactive { get; init; } = true;

    /// <summary>
    /// Most incidents of kind <see cref="IncidentKind.UserMarked"/> kept. "That was slow just now" can be pressed by any
    /// client of a shared collector; its own quota keeps such marks from pushing out detected incidents.
    /// </summary>
    public int MaxUserMarked { get; init; } = 20;

    /// <summary>A window still hung after this long is reported without waiting for it to recover.</summary>
    public TimeSpan HangReportAfter { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>Stall pressure ("some", Linux PSI) above this share of time, in percent, is a trigger.</summary>
    public double PressureThresholdPercent { get; init; } = 20;

    /// <summary>How long pressure must stay above its threshold to become an incident.</summary>
    public TimeSpan PressureDuration { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>The collector runs with administrator / root rights (other users' processes have details).</summary>
    public bool IsElevated { get; init; }

    /// <summary>Incidents kept in memory and on disk; older ones are dropped.</summary>
    public int MaxIncidents { get; init; } = 100;

    /// <summary>Incident file; null keeps incidents in memory only.</summary>
    public string? FilePath { get; init; }

    /// <summary>Cap of the incident file; the oldest incidents are dropped from the file to stay below it.</summary>
    public long MaxFileBytes { get; init; } = DefaultMaxFileBytes;

    /// <summary>Clock; must be the sampler's, so frame timestamps can be compared. Null = system clock.</summary>
    public TimeProvider? TimeProvider { get; init; }
}
