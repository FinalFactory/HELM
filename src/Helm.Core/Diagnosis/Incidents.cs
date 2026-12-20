using Helm.Core.Processes;

namespace Helm.Core.Diagnosis;

/// <summary>A window that stopped answering (spec section 12: UI hang detection).</summary>
/// <param name="ProcessId">Owning process.</param>
/// <param name="ProcessName">Its name.</param>
/// <param name="WindowTitle">Window title, or null.</param>
public sealed record HungWindow(int ProcessId, string ProcessName, string? WindowTitle);

/// <summary>
/// Finds windows that do not answer right now. Cheap enough to poll a few times per second (Windows: enumerate
/// top-level windows and ask the window manager which are hung, without sending them messages). Optional platform
/// feature; called from one thread at a time.
/// </summary>
public interface IHangDetector
{
    /// <summary>Replaces the content of <paramref name="hung"/> with the currently hung windows.</summary>
    void FindHungWindows(List<HungWindow> hung);

    /// <summary>
    /// How long a window must not answer before the OS reports it as hung (Windows <c>IsHungAppWindow</c>: about
    /// 5 s). A window was already hung for this long when it is first seen, so incidents add it to the measured
    /// duration and say so. Zero when the detector reports hangs at once (or does not know).
    /// </summary>
    TimeSpan DetectionDelay => TimeSpan.Zero;
}

public enum IncidentKind : byte
{
    /// <summary>The user pressed "that was slow just now".</summary>
    UserMarked,

    /// <summary>A window did not answer for longer than the hang threshold.</summary>
    Hang,

    /// <summary>Stall pressure (Linux PSI) above its threshold.</summary>
    Pressure,

    /// <summary>An alert rule fired.</summary>
    Alert,
}

/// <summary>
/// One recorded moment of "it felt slow" with evidence (spec section 12). Reads as a sentence plus what supports it,
/// and states what could not be seen instead of guessing a cause.
/// </summary>
/// <param name="Id">Stable id.</param>
/// <param name="Time">When it started.</param>
/// <param name="Kind">What triggered it.</param>
/// <param name="Duration">How long the condition lasted (zero for a user mark).</param>
/// <param name="Summary">One sentence, for example "Explorer did not respond for 1.2 s."</param>
/// <param name="Evidence">Supporting facts: sensors that stood out in the window before the trigger, pressure, top processes.</param>
/// <param name="Limitations">What was not visible ("tracing was off", "not elevated").</param>
/// <param name="TopProcesses">Busiest applications around the moment.</param>
public sealed record Incident(Guid Id, DateTimeOffset Time, IncidentKind Kind, TimeSpan Duration, string Summary,
    IReadOnlyList<string> Evidence, IReadOnlyList<string> Limitations, IReadOnlyList<ProcessHistoryEntry> TopProcesses);
