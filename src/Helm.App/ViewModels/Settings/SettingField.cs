using CommunityToolkit.Mvvm.ComponentModel;
using Helm.Runtime.Settings;

namespace Helm.App.ViewModels.Settings;

/// <summary>
/// One editable setting, identified by its TOML path (<c>collection.fast_interval_milliseconds</c>), so validation
/// errors from <see cref="Runtime.IHelmSession.ApplySettings"/> land next to the field that caused them. Fields edit
/// a draft copy of the settings; <see cref="SettingsDraft"/> compares it with the applied settings.
/// </summary>
public abstract partial class SettingField : ObservableObject
{
    private Action? _edited;
    private string? _validationError;
    private string? _inputError;

    protected SettingField(string path, string label, string? description)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        ArgumentException.ThrowIfNullOrEmpty(label);
        Path = path;
        Label = label;
        Description = description;
    }

    /// <summary>TOML path, as validation messages name it.</summary>
    public string Path { get; }

    public string Label { get; }

    public string? Description { get; }

    public bool HasDescription => !string.IsNullOrEmpty(Description);

    /// <summary>What the setting costs, where it has a cost (spec section 11), for example "~25 ms CPU per read".</summary>
    public string? Cost { get; internal set; }

    public bool HasCost => !string.IsNullOrEmpty(Cost);

    /// <summary>The change takes effect only after a restart.</summary>
    public bool RequiresRestart { get; internal set; }

    /// <summary>
    /// The restart that applies it is the app's (how the window is drawn), not the collector's: "Restart and apply"
    /// restarts HELM even when a separate collector could restart instead.
    /// </summary>
    public bool RestartsApp { get; internal set; }

    /// <summary>Show an "after restart" chip; off where the whole section says so once.</summary>
    public bool ShowsRestartChip { get; internal set; }

    /// <summary>The edited value differs from the applied one.</summary>
    [ObservableProperty]
    public partial bool IsChanged { get; private set; }

    /// <summary>The message shown under the field: an input error, or the validation error of the last apply.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasError))]
    public partial string? Error { get; private set; }

    public bool HasError => Error is not null;

    /// <summary>The text typed cannot be stored (for example letters in a number); blocks Apply.</summary>
    public bool HasInputError => _inputError is not null;

    /// <summary>The draft being edited.</summary>
    protected HelmSettings Edited { get; private set; } = new();

    /// <summary>The settings as applied.</summary>
    protected HelmSettings Baseline { get; private set; } = new();

    /// <summary>True while <see cref="Load"/> copies the draft into the editor, so the editor does not write back.</summary>
    protected bool IsLoading { get; private set; }

    internal void Attach(HelmSettings edited, HelmSettings baseline, Action onEdited)
    {
        Edited = edited;
        Baseline = baseline;
        _edited = onEdited;
        _inputError = null;
        _validationError = null;
        IsLoading = true;
        try
        {
            Load();
        }
        finally
        {
            IsLoading = false;
        }

        UpdateState();
    }

    /// <summary>Whether the value differs between two settings objects.</summary>
    internal abstract bool Differs(HelmSettings first, HelmSettings second);

    /// <summary>Copies this field's value (deeply) from one settings object to another.</summary>
    internal abstract void Copy(HelmSettings from, HelmSettings to);

    /// <summary>Shows a validation error if its path belongs to this field.</summary>
    internal virtual bool TryAcceptError(string path, string message)
    {
        if (!Owns(path))
        {
            return false;
        }

        _validationError = _validationError is null ? message : _validationError + " " + message;
        UpdateState();
        return true;
    }

    internal virtual void ClearValidationErrors()
    {
        _validationError = null;
        UpdateState();
    }

    /// <summary>True for the field's own path and paths below it (<c>display.metric_colors.cpu</c>, <c>alerts.rules[2]</c>).</summary>
    protected bool Owns(string path) =>
        string.Equals(path, Path, StringComparison.Ordinal) ||
        (path.Length > Path.Length && path.StartsWith(Path, StringComparison.Ordinal) && path[Path.Length] is '.' or '[');

    /// <summary>Reads the draft into the editor.</summary>
    protected abstract void Load();

    /// <summary>The editor wrote a new value into the draft (or could not): refresh state and tell the draft.</summary>
    protected void Commit(string? inputError = null)
    {
        _inputError = inputError;
        _validationError = null;
        UpdateState();
        _edited?.Invoke();
    }

    private void UpdateState()
    {
        IsChanged = _inputError is not null || Differs(Edited, Baseline);
        Error = _inputError ?? _validationError;
    }
}

/// <summary>A field with a typed value read and written through delegates.</summary>
public abstract class SettingField<T> : SettingField
{
    private readonly Func<HelmSettings, T> _get;
    private readonly Action<HelmSettings, T> _set;
    private readonly IEqualityComparer<T> _comparer;
    private readonly Func<T, T> _copy;

    protected SettingField(string path, string label, string? description, Func<HelmSettings, T> get,
        Action<HelmSettings, T> set, IEqualityComparer<T>? comparer = null, Func<T, T>? copy = null)
        : base(path, label, description)
    {
        ArgumentNullException.ThrowIfNull(get);
        ArgumentNullException.ThrowIfNull(set);
        _get = get;
        _set = set;
        _comparer = comparer ?? EqualityComparer<T>.Default;
        _copy = copy ?? (static v => v);
    }

    /// <summary>The draft's value.</summary>
    protected T Value => _get(Edited);

    internal override bool Differs(HelmSettings first, HelmSettings second) =>
        !_comparer.Equals(_get(first), _get(second));

    internal override void Copy(HelmSettings from, HelmSettings to) => _set(to, _copy(_get(from)));

    /// <summary>Writes a value into the draft.</summary>
    protected void Store(T value)
    {
        _set(Edited, value);
        Commit();
    }
}
