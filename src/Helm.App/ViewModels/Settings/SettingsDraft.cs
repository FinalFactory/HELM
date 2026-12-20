using System.Globalization;
using Helm.App.Services;
using Helm.Runtime;
using Helm.Runtime.Settings;

namespace Helm.App.ViewModels.Settings;

/// <summary>
/// The settings being edited: a <see cref="HelmSettings.Clone"/> of the applied settings that the fields of all form
/// sections write into. Apply copies exactly the edited fields onto the current settings (so modules switched in the
/// meantime are kept), calls <see cref="IHelmSession.ApplySettings"/> and maps validation errors back to fields by
/// their path.
/// </summary>
/// <remarks>UI thread only.</remarks>
public sealed class SettingsDraft : PendingChangesViewModel
{
    private readonly IHelmSession _session;
    private readonly IReadOnlyList<SettingField> _fields;
    private readonly List<string> _appRestartApplied = [];
    private HelmSettings _baseline;
    private HelmSettings _edited;

    public SettingsDraft(IHelmSession session, RestartTarget restart, IReadOnlyList<SettingField> fields)
        : base(restart)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(fields);
        _session = session;
        _fields = fields;
        _baseline = session.Settings;
        _edited = _baseline.Clone();
        AttachAll();
    }

    /// <summary>Raised after any field changed, was reverted or was reloaded.</summary>
    public event Action? Changed;

    public IReadOnlyList<SettingField> Fields => _fields;

    /// <summary>The draft (for previews such as the alert editor's units).</summary>
    public HelmSettings Edited => _edited;

    /// <summary>
    /// The applied settings changed (an apply, or the file was edited by hand): fields the user has not touched take
    /// the new values, edited fields keep theirs.
    /// </summary>
    public void Rebase(HelmSettings applied)
    {
        ArgumentNullException.ThrowIfNull(applied);
        var edited = applied.Clone();
        foreach (var field in _fields)
        {
            if (field.IsChanged && !field.HasInputError)
            {
                field.Copy(_edited, edited);
            }
        }

        _baseline = applied;
        _edited = edited;
        AttachAll();
    }

    protected override bool ApplyCore()
    {
        if (!CanApply)
        {
            return false;
        }

        var next = _session.Settings;
        foreach (var field in _fields)
        {
            if (field.IsChanged)
            {
                field.Copy(_edited, next);
            }
        }

        var appRestart = _fields.Where(static f => f.IsChanged && f.RestartsApp).Select(static f => f.Path).ToList();
        var result = _session.ApplySettings(next);
        foreach (var field in _fields)
        {
            field.ClearValidationErrors();
        }

        if (!result.Succeeded)
        {
            var unmatched = new List<string>();
            foreach (var error in result.Errors)
            {
                var (path, message) = SplitError(error);
                if (path is null || !_fields.Any(f => f.TryAcceptError(path, message)))
                {
                    unmatched.Add(error);
                }
            }

            Errors = unmatched;
            RestartNote = null;
            Update();
            var fields = _fields.Count(static f => f.HasError);
            Messages = fields switch
            {
                0 => ["Nothing was applied."],
                1 => ["Nothing was applied: 1 setting needs attention."],
                _ => ["Nothing was applied: " + fields.ToString(CultureInfo.InvariantCulture) + " settings need attention."],
            };
            return false;
        }

        Errors = [];
        // The session knows what its own restart applies; how the window is drawn only the app knows.
        _appRestartApplied.AddRange(appRestart.Except(_appRestartApplied));
        var restartRequired = result.RestartRequired
            .Concat(appRestart.Where(p => !result.RestartRequired.Any(r => r.StartsWith(p, StringComparison.Ordinal))))
            .ToList();
        Messages = restartRequired.Count > 0
            ? [.. restartRequired.Select(static r => "Takes effect after a restart: " + r)]
            : ["Applied."];
        RestartNote = restartRequired.Count > 0
            ? $"Saved. These settings take effect when {RestartTargetNameFor(_appRestartApplied.Count > 0)} restarts."
            : null;
        _baseline = _session.Settings;
        _edited = _baseline.Clone();
        AttachAll();
        return true;
    }

    protected override void RevertCore()
    {
        _edited = _baseline.Clone();
        Errors = [];
        Messages = [];
        AttachAll();
    }

    /// <summary>
    /// Splits a validator message "collection.fast_interval_milliseconds: 0 is outside 50 to 3600000." into its path
    /// and text; a message without a path returns a null path.
    /// </summary>
    public static (string? Path, string Message) SplitError(string error)
    {
        ArgumentNullException.ThrowIfNull(error);
        var colon = error.IndexOf(": ", StringComparison.Ordinal);
        if (colon <= 0 || error.AsSpan(0, colon).Contains(' '))
        {
            return (null, error);
        }

        var message = error[(colon + 2)..];
        return (error[..colon], message.Length > 0 ? char.ToUpperInvariant(message[0]) + message[1..] : message);
    }

    private void AttachAll()
    {
        foreach (var field in _fields)
        {
            field.Attach(_edited, _baseline, Update);
        }

        Update();
    }

    private void Update()
    {
        var count = 0;
        var restart = false;
        var valid = true;
        foreach (var field in _fields)
        {
            if (field.IsChanged)
            {
                count++;
                restart |= field.RequiresRestart;
            }

            valid &= !field.HasInputError;
        }

        ChangeCount = count;
        CanApply = count > 0 && valid;
        OffersRestart = restart;
        RestartsApp = _appRestartApplied.Count > 0 || _fields.Any(static f => f.IsChanged && f.RestartsApp);
        if (count > 0)
        {
            // A new edit replaces the outcome of the last apply.
            Messages = [];
            RestartNote = null;
        }

        Changed?.Invoke();
    }
}
