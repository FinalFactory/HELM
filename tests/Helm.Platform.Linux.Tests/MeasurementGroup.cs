namespace Helm.Platform.Linux.Tests;

/// <summary>
/// Live tests that measure allocations or cost across all processes run alone: other test classes start and stop
/// processes and sockets, and a new process may allocate its entry, which would fail a zero-allocation check.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class MeasurementGroup
{
    public const string Name = "Linux measurements (serial)";
}
