using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using Helm.App.Formatting;
using Helm.Core.Sensors;

namespace Helm.App.ViewModels.Performance;

/// <summary>
/// One sensor provider's health on the Hardware page: state with a status dot, sensor count, average sample time,
/// the last error and what it could not offer (its diagnostics). Updated in place each refresh.
/// </summary>
public sealed partial class ProviderRowViewModel(string name) : ObservableObject
{
    public string Name { get; } = name;

    [ObservableProperty]
    public partial string StateText { get; private set; } = "";

    /// <summary>Sampling normally (green dot).</summary>
    [ObservableProperty]
    public partial bool IsHealthy { get; private set; }

    /// <summary>Recent samples failed (warning dot).</summary>
    [ObservableProperty]
    public partial bool IsFailing { get; private set; }

    /// <summary>Faulted and waiting for a retry (critical dot).</summary>
    [ObservableProperty]
    public partial bool IsFaulted { get; private set; }

    [ObservableProperty]
    public partial string SensorsText { get; private set; } = "";

    [ObservableProperty]
    public partial string AverageText { get; private set; } = SensorFormatter.NotAvailable;

    [ObservableProperty]
    public partial string? LastError { get; private set; }

    [ObservableProperty]
    public partial bool HasError { get; private set; }

    /// <summary>Diagnostics, one per line.</summary>
    [ObservableProperty]
    public partial string Diagnostics { get; private set; } = "";

    [ObservableProperty]
    public partial bool HasDiagnostics { get; private set; }

    public void Update(ProviderStatus status)
    {
        ArgumentNullException.ThrowIfNull(status);
        StateText = status.State switch
        {
            ProviderState.Pending => "pending",
            ProviderState.Active => "active",
            ProviderState.Idle => "idle",
            ProviderState.Failing => "failing",
            _ => "faulted",
        };
        IsHealthy = status.State == ProviderState.Active;
        IsFailing = status.State == ProviderState.Failing;
        IsFaulted = status.State == ProviderState.Faulted;
        SensorsText = status.SensorCount.ToString(CultureInfo.InvariantCulture);
        // Before its first sample a provider has no average: a dash, not "0 ms".
        AverageText = status.SampleCount > 0
            ? ValueFormatter.FormatDuration(status.AverageSampleDuration).ToString()
            : SensorFormatter.NotAvailable;
        LastError = status.LastError;
        HasError = !string.IsNullOrEmpty(status.LastError);
        Diagnostics = string.Join(Environment.NewLine, status.Diagnostics);
        HasDiagnostics = status.Diagnostics.Count > 0;
    }
}
