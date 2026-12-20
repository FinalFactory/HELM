using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Helm.App.Services;

namespace Helm.App.ViewModels.Settings;

/// <summary>
/// The bottom bar of a settings section: changes are collected first and applied together ("3 changes · Revert ·
/// Apply · Restart and apply"), then the result is shown in the same place.
/// </summary>
public abstract partial class PendingChangesViewModel : ObservableObject
{
    /// <summary>Shown after "Restart collector and apply": the window stays, the session reconnects.</summary>
    public const string CollectorRestartingMessage =
        "The collector is restarting and applies the changes as it starts; HELM reconnects by itself.";

    private readonly RestartTarget _restart;

    protected PendingChangesViewModel(RestartTarget restart)
    {
        ArgumentNullException.ThrowIfNull(restart);
        _restart = restart;
    }

    /// <summary>"Restart HELM and apply", or "Restart collector and apply" when a separate collector restarts instead.</summary>
    public string RestartAndApplyText => _restart.RestartAndApplyTextFor(RestartsApp);

    /// <summary>"Restart HELM", or "Restart collector".</summary>
    public string RestartNowText => _restart.RestartNowTextFor(RestartsApp);

    /// <summary>"HELM" or "the collector", for restart notes that name what restarts.</summary>
    protected string RestartTargetNameFor(bool app) => _restart.TargetNameFor(app);

    /// <summary>
    /// A pending or applied change needs the app itself to restart (how the window is drawn): the restart buttons
    /// restart HELM, not a separate collector.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RestartAndApplyText), nameof(RestartNowText))]
    public partial bool RestartsApp { get; protected set; }

    /// <summary>Number of edited settings that differ from the applied ones.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ChangeText), nameof(HasChanges), nameof(IsBarVisible), nameof(ShowRestartNow))]
    public partial int ChangeCount { get; protected set; }

    /// <summary>"1 change", "3 changes".</summary>
    public string ChangeText => ChangeCount == 1
        ? "1 change"
        : ChangeCount.ToString(CultureInfo.InvariantCulture) + " changes";

    public bool HasChanges => ChangeCount > 0;

    /// <summary>All changes can be applied (none has an input error).</summary>
    [ObservableProperty]
    public partial bool CanApply { get; protected set; }

    /// <summary>A change only takes full effect after a restart: offer "Restart and apply".</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowRestartAndApply))]
    public partial bool OffersRestart { get; protected set; }

    public bool ShowRestartAndApply => OffersRestart && _restart.IsAvailable;

    /// <summary>What the last apply did, for the user.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasMessages), nameof(IsBarVisible))]
    public partial IReadOnlyList<string> Messages { get; protected set; } = [];

    public bool HasMessages => Messages.Count > 0;

    /// <summary>Errors that belong to no field on screen.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasErrors), nameof(IsBarVisible))]
    public partial IReadOnlyList<string> Errors { get; protected set; } = [];

    public bool HasErrors => Errors.Count > 0;

    /// <summary>A calm note that something waits for the next start, with "Restart now"; null when nothing does.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasRestartNote), nameof(ShowRestartNow), nameof(IsBarVisible))]
    public partial string? RestartNote { get; protected set; }

    public bool HasRestartNote => RestartNote is not null;

    /// <summary>"Restart now" after an apply; while changes are pending "Restart and apply" takes its place.</summary>
    public bool ShowRestartNow => RestartNote is not null && _restart.IsAvailable && !HasChanges;

    public bool IsBarVisible => HasChanges || HasMessages || HasErrors || HasRestartNote;

    /// <summary>Applies the changes; false when nothing was applied (validation failed).</summary>
    protected abstract bool ApplyCore();

    protected abstract void RevertCore();

    [RelayCommand]
    public void Apply() => ApplyCore();

    [RelayCommand]
    public void Revert() => RevertCore();

    [RelayCommand]
    public void RestartAndApply()
    {
        if (ApplyCore())
        {
            Restart();
        }
    }

    [RelayCommand]
    public void RestartNow() => Restart();

    /// <summary>
    /// A collector restart leaves the window open: the waiting note is replaced by what happens now, and the module
    /// states refresh once the session has reconnected. A refusal keeps the note and says why. An app restart closes
    /// the window.
    /// </summary>
    private void Restart()
    {
        switch (_restart.Restart(RestartsApp, out var failure))
        {
            case RestartKind.Collector:
                RestartNote = null;
                Errors = [];
                Messages = [CollectorRestartingMessage];
                break;
            case RestartKind.Refused:
                Errors = ["The collector did not restart: " +
                    (string.IsNullOrWhiteSpace(failure) ? "it gave no reason." : failure.Trim())];
                break;
        }
    }
}
