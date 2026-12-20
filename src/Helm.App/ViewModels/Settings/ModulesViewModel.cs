using CommunityToolkit.Mvvm.ComponentModel;
using Helm.App.Services;
using Helm.Runtime;

namespace Helm.App.ViewModels.Settings;

/// <summary>One module in Settings → Modules: switch, name, description, cost, state chips and provider names.</summary>
public sealed partial class ModuleRowViewModel : ObservableObject
{
    private readonly Action _edited;
    private bool _ready;

    internal ModuleRowViewModel(ModuleState state, Action edited)
    {
        _edited = edited;
        Id = state.Info.Id;
        Name = state.Info.Name;
        Description = state.Info.Description;
        Cost = state.Info.Cost;
        RequiresRestartToUnload = state.Info.RequiresRestartToUnload;
        Update(state);
        IsEnabled = state.Enabled;
        _ready = true;
    }

    public string Id { get; }

    public string Name { get; }

    public string Description { get; }

    public string? Cost { get; }

    public bool HasCost => !string.IsNullOrEmpty(Cost);

    /// <summary>Part of the module's cost (a native library) stays until HELM restarts after it is switched off.</summary>
    public bool RequiresRestartToUnload { get; }

    /// <summary>The switch: what the user wants, not yet applied.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsChanged), nameof(NeedsRestartToRelease))]
    public partial bool IsEnabled { get; set; }

    /// <summary>Switched on in the applied settings.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsChanged), nameof(NeedsRestartToRelease))]
    public partial bool AppliedEnabled { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsOff), nameof(NeedsRestartToRelease))]
    public partial bool IsLoaded { get; private set; }

    [ObservableProperty]
    public partial bool IsRestartPending { get; private set; }

    /// <summary>"Off" chip: not running.</summary>
    public bool IsOff => !IsLoaded;

    /// <summary>"nvml-gpu · nvml-power", or empty when no provider runs.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasProviders))]
    public partial string ProvidersText { get; private set; } = "";

    public bool HasProviders => ProvidersText.Length > 0;

    public bool IsChanged => IsEnabled != AppliedEnabled;

    /// <summary>This pending change switches off a loaded module whose memory only a restart releases.</summary>
    public bool NeedsRestartToRelease => IsChanged && !IsEnabled && IsLoaded && RequiresRestartToUnload;

    internal void Update(ModuleState state)
    {
        var keep = IsChanged;
        AppliedEnabled = state.Enabled;
        IsLoaded = state.Loaded;
        IsRestartPending = state.RestartPending;
        ProvidersText = string.Join(" · ", state.ProviderNames);
        if (!keep)
        {
            IsEnabled = state.Enabled;
        }
    }

    internal void Reset() => IsEnabled = AppliedEnabled;

    partial void OnIsEnabledChanged(bool value)
    {
        if (_ready)
        {
            _edited();
        }
    }
}

/// <summary>
/// Settings → Modules (the user's key requirement): switching a module does not apply at once; the bar collects the
/// changes and offers Apply, and "Restart and apply" when a loaded module that keeps native memory is switched off.
/// </summary>
public sealed class ModulesViewModel : PendingChangesViewModel
{
    /// <summary>The calm note after a module that keeps memory until HELM restarts was switched off.</summary>
    public const string ReleasedAtNextStartNote = "Turned off. Its memory is released when HELM restarts.";

    private readonly IHelmSession _session;
    private bool _updating;

    public ModulesViewModel(IHelmSession session, RestartTarget restart)
        : base(restart)
    {
        ArgumentNullException.ThrowIfNull(session);
        _session = session;
        var rows = new List<ModuleRowViewModel>();
        foreach (var state in session.Modules)
        {
            rows.Add(new ModuleRowViewModel(state, Update));
        }

        Rows = rows;
        Update();
        RestartNote = Rows.Any(static r => r.IsRestartPending) ? PendingReleaseNote() : null;
    }

    public IReadOnlyList<ModuleRowViewModel> Rows { get; }

    /// <summary>"No modules" explanation when the session reports none (should not happen with a live session).</summary>
    public bool IsEmpty => Rows.Count == 0;

    /// <summary>Raised after a switch changed or the module states were refreshed.</summary>
    public event Action? Changed;

    /// <summary>Reads the module states again (after an apply, or when the settings file changed).</summary>
    public void Refresh()
    {
        _updating = true;
        try
        {
            foreach (var state in _session.Modules)
            {
                Rows.FirstOrDefault(r => r.Id == state.Info.Id)?.Update(state);
            }
        }
        finally
        {
            _updating = false;
        }

        Update();
    }

    protected override bool ApplyCore()
    {
        var changes = new Dictionary<string, bool>(StringComparer.Ordinal);
        foreach (var row in Rows)
        {
            if (row.IsChanged)
            {
                changes[row.Id] = row.IsEnabled;
            }
        }

        if (changes.Count == 0)
        {
            return false;
        }

        var result = _session.ApplyModules(changes);

        // Switches the session took become the applied state; one it refused stays pending, next to its message.
        Refresh();
        Messages = result.Messages;
        Errors = [];
        RestartNote = result.RestartRecommended || Rows.Any(static r => r.IsRestartPending)
            ? PendingReleaseNote()
            : null;
        return true;
    }

    private string PendingReleaseNote() =>
        $"Turned off. Its memory is released when {RestartTargetNameFor(app: false)} restarts.";

    protected override void RevertCore()
    {
        _updating = true;
        try
        {
            foreach (var row in Rows)
            {
                row.Reset();
            }
        }
        finally
        {
            _updating = false;
        }

        Update();
    }

    private void Update()
    {
        if (_updating)
        {
            return;
        }

        var count = 0;
        var restart = false;
        foreach (var row in Rows)
        {
            if (row.IsChanged)
            {
                count++;
                restart |= row.NeedsRestartToRelease;
            }
        }

        ChangeCount = count;
        CanApply = count > 0;
        OffersRestart = restart;
        if (count > 0)
        {
            Messages = [];
        }

        Changed?.Invoke();
    }
}
