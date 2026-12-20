using Helm.App.DesignData;
using Helm.Core.History;
using Helm.Core.Platform;
using Helm.Core.Processes;
using Helm.Core.Sensors;
using Helm.Runtime;
using Helm.Runtime.Settings;

namespace Helm.App.Tests.Pages;

/// <summary>
/// A <see cref="FakeSession"/> with its history or process history replaced: a gap where HELM "was not running",
/// or no per-process history at all. Everything else is delegated.
/// </summary>
internal sealed class HistoryTestSession(FakeSession inner, IHistoryReader? history = null,
    IProcessHistory? processHistory = null) : IHelmSession
{
    public FakeSession Inner { get; } = inner;

    public string PlatformName => Inner.PlatformName;
    public IHostInfo? Host => Inner.Host;
    public CollectorInfo Collector => Inner.Collector;
    public SensorSnapshot Latest => Inner.Latest;
    public IHistoryReader History { get; } = history ?? inner.History;
    public ProcessSnapshot Processes => Inner.Processes;
    public IProcessHistory ProcessHistory { get; } = processHistory ?? inner.ProcessHistory;
    public IProcessControl? ProcessControl => Inner.ProcessControl;
    public IReadOnlyList<string> Diagnostics => Inner.Diagnostics;
    public IReadOnlyList<ModuleState> Modules => Inner.Modules;
    public HelmSettings Settings => Inner.Settings;
    public IReadOnlyList<AlertEvent> Alerts => Inner.Alerts;

    public bool ProcessesVisible
    {
        get => Inner.ProcessesVisible;
        set => Inner.ProcessesVisible = value;
    }

    public event Action? SampleArrived
    {
        add => Inner.SampleArrived += value;
        remove => Inner.SampleArrived -= value;
    }

    public event Action? ProcessesUpdated
    {
        add => Inner.ProcessesUpdated += value;
        remove => Inner.ProcessesUpdated -= value;
    }

    public event Action? SettingsChanged
    {
        add => Inner.SettingsChanged += value;
        remove => Inner.SettingsChanged -= value;
    }

    public event Action<AlertEvent>? AlertChanged
    {
        add => Inner.AlertChanged += value;
        remove => Inner.AlertChanged -= value;
    }

    public IDisposable RequestSensor(SensorId sensor) => Inner.RequestSensor(sensor);
    public void SetInteractive(bool interactive) => Inner.SetInteractive(interactive);
    public void SampleNow() => Inner.SampleNow();
    public IReadOnlyList<ProviderStatus> GetProviderStatuses() => Inner.GetProviderStatuses();
    public SamplerStatistics GetStatistics() => Inner.GetStatistics();
    public ResourceUsage GetResourceUsage() => Inner.GetResourceUsage();
    public ModuleApplyResult ApplyModules(IReadOnlyDictionary<string, bool> enabled) => Inner.ApplyModules(enabled);
    public SettingsApplyResult ApplySettings(HelmSettings settings) => Inner.ApplySettings(settings);
    public void Dispose() => Inner.Dispose();
}

/// <summary>A history with a hole: every bucket that starts inside <c>[from, to)</c> reads as a gap.</summary>
internal sealed class GappedHistory(IHistoryReader inner, DateTimeOffset from, DateTimeOffset to) : IHistoryReader
{
    public IReadOnlyList<HistoryTier> Tiers => inner.Tiers;

    public bool Contains(SensorId sensor) => inner.Contains(sensor);

    public (DateTimeOffset Oldest, DateTimeOffset Newest)? GetRange(SensorId sensor) => inner.GetRange(sensor);

    public int Read(SensorId sensor, DateTimeOffset oldest, DateTimeOffset newest, TimeSpan resolution,
        Span<HistoryPoint> destination)
    {
        var count = inner.Read(sensor, oldest, newest, resolution, destination);
        for (var i = 0; i < count; i++)
        {
            if (destination[i].Time >= from && destination[i].Time < to)
            {
                destination[i] = new HistoryPoint(destination[i].Time, double.NaN, double.NaN, double.NaN);
            }
        }

        return count;
    }
}
