namespace Helm.Core.Platform;

/// <summary>Raw system memory figures in bytes.</summary>
/// <remarks>Called only from the sampling thread.</remarks>
public interface IMemorySource
{
    /// <summary>Which <see cref="MemoryReading"/> fields this platform fills.</summary>
    MemoryFields SupportedFields { get; }

    bool TryRead(out MemoryReading reading);
}

/// <summary>
/// One memory reading in bytes. "Used" is the platform's own definition (macOS counts compressed and wired memory,
/// Linux uses total minus available); when a platform has none, the core derives it as total minus available.
/// </summary>
public struct MemoryReading
{
    public ulong Total;
    public ulong Available;
    public ulong Used;

    /// <summary>File cache that can be reclaimed.</summary>
    public ulong Cached;
    public ulong SwapTotal;
    public ulong SwapUsed;

    /// <summary>Memory promised to processes (Windows commit charge, Linux Committed_AS).</summary>
    public ulong CommitTotal;

    /// <summary>Upper bound of <see cref="CommitTotal"/> (Windows commit limit, Linux CommitLimit).</summary>
    public ulong CommitLimit;
}

[Flags]
public enum MemoryFields
{
    None = 0,
    Total = 1 << 0,
    Available = 1 << 1,
    Used = 1 << 2,
    Cached = 1 << 3,
    SwapTotal = 1 << 4,
    SwapUsed = 1 << 5,
    CommitTotal = 1 << 6,
    CommitLimit = 1 << 7,
}
