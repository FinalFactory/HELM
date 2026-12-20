using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Helm.App.Formatting;
using Helm.App.ViewModels.Alerts;
using Helm.Core.Sensors;
using Helm.Runtime.Settings;

namespace Helm.App.ViewModels.Settings;

/// <summary>A sensor or role an alert rule can watch, for the sensor picker.</summary>
/// <param name="Reference">What the rule stores: a sensor id, or <c>role:</c> and a role name.</param>
/// <param name="Title">"CPU · Utilization", or the role's words ("GPU temperature (any GPU)").</param>
/// <param name="Detail">The id, or which sensor the role finds now.</param>
/// <param name="Unit">The canonical unit, in which the threshold is entered.</param>
public sealed record SensorChoice(string Reference, string Title, string Detail, SensorUnit Unit)
{
    public string UnitSymbol => ValueFormatter.UnitSymbol(Unit);
}

/// <summary>The sensors of the catalog as picker entries: roles first (they survive hardware changes), then sensors.</summary>
public static class SensorChoices
{
    public const string RolePrefix = "role:";

    public static IReadOnlyList<SensorChoice> From(SensorCatalog catalog)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        var choices = new List<SensorChoice>();
        var roles = new HashSet<SensorRole>();
        foreach (var sensor in catalog.Sensors)
        {
            if (sensor.Role != SensorRole.None && roles.Add(sensor.Role))
            {
                choices.Add(new SensorChoice(RolePrefix + sensor.Role, RoleTitle(sensor.Role),
                    "first match: " + AlertItemViewModel.SensorTitle(catalog, sensor), sensor.Unit));
            }
        }

        choices.Sort(static (a, b) => string.CompareOrdinal(a.Title, b.Title));
        foreach (var sensor in catalog.Sensors)
        {
            choices.Add(new SensorChoice(sensor.Id.Value, AlertItemViewModel.SensorTitle(catalog, sensor),
                sensor.Id.Value, sensor.Unit));
        }

        return choices;
    }

    /// <summary>Finds the unit and title of a rule's sensor text in the catalog; null when nothing matches now.</summary>
    public static SensorChoice? Resolve(SensorCatalog catalog, string? reference)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        if (!SettingsValidator.TryParseSensorReference(reference, out var id, out var role))
        {
            return null;
        }

        if (role != SensorRole.None)
        {
            return catalog.FindFirst(role) is { } first
                ? new SensorChoice(RolePrefix + role, RoleTitle(role), AlertItemViewModel.SensorTitle(catalog, first),
                    first.Unit)
                : null;
        }

        return catalog.TryGetSensor(id, out var sensor)
            ? new SensorChoice(id.Value, AlertItemViewModel.SensorTitle(catalog, sensor), id.Value, sensor.Unit)
            : null;
    }

    /// <summary>"GpuTemperature" → "GPU temperature (role)": the role's words, acronyms in capitals.</summary>
    public static string RoleTitle(SensorRole role)
    {
        var name = role.ToString();
        var words = new List<string>();
        var start = 0;
        for (var i = 1; i <= name.Length; i++)
        {
            if (i == name.Length || char.IsUpper(name[i]))
            {
                var word = name[start..i];
                words.Add(word is "Cpu" or "Gpu" ? word.ToUpperInvariant()
                    : words.Count == 0 ? word : word.ToLowerInvariant());
                start = i;
            }
        }

        return string.Join(' ', words) + " (role)";
    }
}

/// <summary>One rule in the list of Settings → Alerts.</summary>
public sealed partial class AlertRuleRowViewModel : ObservableObject
{
    private readonly AlertRulesField _owner;
    private bool _loading;

    internal AlertRuleRowViewModel(AlertRule rule, string summary, AlertRulesField owner)
    {
        _owner = owner;
        Rule = rule;
        Summary = summary;
        _loading = true;
        IsEnabled = rule.Enabled;
        _loading = false;
    }

    internal AlertRule Rule { get; }

    public string Name => Rule.Name.Length > 0 ? Rule.Name : Rule.Id;

    /// <summary>"CPU · Utilization above 90.0 % for 1 min".</summary>
    public string Summary { get; }

    /// <summary>"warning" or "critical": the chip next to the name, in that state's colour.</summary>
    public string SeverityText => Rule.Severity == AlertSeverity.Critical ? "critical" : "warning";

    public bool IsCritical => Rule.Severity == AlertSeverity.Critical;

    [ObservableProperty]
    public partial bool IsEnabled { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasError))]
    public partial string? Error { get; internal set; }

    public bool HasError => Error is not null;

    partial void OnIsEnabledChanged(bool value)
    {
        if (!_loading)
        {
            _owner.SetEnabled(this, value);
        }
    }

    [RelayCommand]
    private void Edit() => _owner.BeginEdit(this);

    [RelayCommand]
    private void Delete() => _owner.Delete(this);
}

/// <summary>
/// The rule editor: name, sensor (id or role, picked from the catalog), condition, threshold in the sensor's unit
/// and duration. Edits a copy; Save writes it into the draft.
/// </summary>
public sealed partial class AlertRuleEditorViewModel : ObservableObject
{
    private const int MaxSuggestions = 60;

    private readonly AlertRulesField _owner;
    private readonly IReadOnlyList<SensorChoice> _choices;
    private readonly SensorCatalog _catalog;
    private readonly ValueFormatter _formatter;

    internal AlertRuleEditorViewModel(AlertRulesField owner, AlertRule? existing, SensorCatalog catalog,
        ValueFormatter formatter)
    {
        _owner = owner;
        _catalog = catalog;
        _formatter = formatter;
        _choices = SensorChoices.From(catalog);
        Existing = existing;
        Name = existing?.Name ?? "";
        SensorText = existing?.Sensor ?? "";
        ThresholdText = existing is null ? "" : existing.Threshold.ToString("0.###", CultureInfo.InvariantCulture);
        DurationText = (existing?.DurationSeconds ?? 60).ToString(CultureInfo.InvariantCulture);
        Conditions =
        [
            new ChoiceOption(AlertCondition.Above, "Above", SelectCondition) { IsFirst = true },
            new ChoiceOption(AlertCondition.Below, "Below", SelectCondition) { IsLast = true },
        ];
        SelectCondition(Conditions[existing?.Condition == AlertCondition.Below ? 1 : 0]);
        Severities =
        [
            new ChoiceOption(AlertSeverity.Warning, "Warning", SelectSeverity) { IsFirst = true },
            new ChoiceOption(AlertSeverity.Critical, "Critical", SelectSeverity) { IsLast = true },
        ];
        SelectSeverity(Severities[existing?.Severity == AlertSeverity.Critical ? 1 : 0]);
        UpdateSensor();
    }

    internal AlertRule? Existing { get; }

    /// <summary>"New rule" or "Edit rule".</summary>
    public string Heading => Existing is null ? "NEW RULE" : "EDIT RULE";

    [ObservableProperty]
    public partial string Name { get; set; }

    /// <summary>A sensor id or <c>role:</c> and a role name; typing filters the suggestions.</summary>
    [ObservableProperty]
    public partial string SensorText { get; set; }

    [ObservableProperty]
    public partial IReadOnlyList<SensorChoice> Suggestions { get; private set; } = [];

    [ObservableProperty]
    public partial SensorChoice? SelectedSuggestion { get; set; }

    /// <summary>"CPU · Utilization", or a note that the sensor is not present on this machine.</summary>
    [ObservableProperty]
    public partial string SensorTitle { get; private set; } = "";

    /// <summary>The threshold's unit ("%", "°C", "B/s").</summary>
    [ObservableProperty]
    public partial string Unit { get; private set; } = "";

    public IReadOnlyList<ChoiceOption> Conditions { get; }

    /// <summary>Warning (amber) or critical (red): how the alert is coloured in the status bar, the toast and lists.</summary>
    public IReadOnlyList<ChoiceOption> Severities { get; }

    [ObservableProperty]
    public partial string ThresholdText { get; set; }

    /// <summary>The threshold as the UI shows values ("= 8.0 GiB", "= 194.0 °F"), or empty.</summary>
    [ObservableProperty]
    public partial string ThresholdPreview { get; private set; } = "";

    [ObservableProperty]
    public partial string DurationText { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasError))]
    public partial string? Error { get; private set; }

    public bool HasError => Error is not null;

    private AlertCondition Condition { get; set; }

    private AlertSeverity Severity { get; set; }

    private SensorUnit? ResolvedUnit { get; set; }

    partial void OnSensorTextChanged(string value) => UpdateSensor();

    partial void OnThresholdTextChanged(string value) => UpdatePreview();

    partial void OnSelectedSuggestionChanged(SensorChoice? value)
    {
        if (value is not null && value.Reference != SensorText)
        {
            SensorText = value.Reference;
        }
    }

    private void SelectCondition(ChoiceOption option)
    {
        foreach (var o in Conditions)
        {
            o.IsSelected = ReferenceEquals(o, option);
        }

        Condition = (AlertCondition)option.Value;
    }

    private void SelectSeverity(ChoiceOption option)
    {
        foreach (var o in Severities)
        {
            o.IsSelected = ReferenceEquals(o, option);
        }

        Severity = (AlertSeverity)option.Value;
    }

    private void UpdateSensor()
    {
        var text = SensorText.Trim();
        var resolved = SensorChoices.Resolve(_catalog, text);
        ResolvedUnit = resolved?.Unit;
        Unit = resolved is null ? "" : resolved.UnitSymbol;
        SensorTitle = resolved is not null ? resolved.Title + (resolved.Reference.StartsWith(SensorChoices.RolePrefix,
                StringComparison.Ordinal) ? " · now " + resolved.Detail : "")
            : text.Length == 0 ? "" : "Not on this machine now; the rule waits until it appears.";

        var matches = new List<SensorChoice>();
        foreach (var choice in _choices)
        {
            if (text.Length == 0 || choice.Reference.Contains(text, StringComparison.OrdinalIgnoreCase) ||
                choice.Title.Contains(text, StringComparison.OrdinalIgnoreCase))
            {
                matches.Add(choice);
                if (matches.Count == MaxSuggestions)
                {
                    break;
                }
            }
        }

        Suggestions = matches;
        UpdatePreview();
    }

    private void UpdatePreview()
    {
        ThresholdPreview = ResolvedUnit is { } unit &&
            double.TryParse(ThresholdText, NumberStyles.Float, CultureInfo.InvariantCulture, out var threshold) &&
            double.IsFinite(threshold)
                ? "= " + _formatter.Format(threshold, unit)
                : "";
    }

    [RelayCommand]
    private void Save()
    {
        if (!SettingsValidator.TryParseSensorReference(SensorText, out _, out _))
        {
            Error = "Pick a sensor, or type a sensor id or role:<RoleName>.";
            return;
        }

        if (!double.TryParse(ThresholdText, NumberStyles.Float, CultureInfo.InvariantCulture, out var threshold) ||
            !double.IsFinite(threshold))
        {
            Error = "Enter the threshold as a number" + (Unit.Length > 0 ? " in " + Unit + "." : ".");
            return;
        }

        if (!int.TryParse(DurationText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var duration) ||
            duration < 0)
        {
            Error = "Enter the duration in whole seconds.";
            return;
        }

        Error = null;
        _owner.Save(this, new AlertRule
        {
            Id = Existing?.Id ?? "",
            Name = Name.Trim(),
            Enabled = Existing?.Enabled ?? true,
            Sensor = SensorText.Trim(),
            Condition = Condition,
            Threshold = threshold,
            DurationSeconds = duration,
            Severity = Severity,
        });
    }

    [RelayCommand]
    private void Cancel() => _owner.EndEdit();
}

/// <summary>The rule list as one setting (<c>alerts.rules</c>): add, edit, delete and switch rules in the draft.</summary>
public sealed partial class AlertRulesField : SettingField<List<AlertRule>>
{
    private readonly Func<SensorCatalog> _catalog;
    private readonly Func<ValueFormatter> _formatter;

    public AlertRulesField(Func<SensorCatalog> catalog, Func<ValueFormatter> formatter)
        : base("alerts.rules", "Rules", "A sensor above or below a threshold for at least a duration.",
            static s => s.Alerts.Rules, static (s, v) => s.Alerts.Rules = v, RuleListComparer.Instance, CloneRules)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(formatter);
        _catalog = catalog;
        _formatter = formatter;
    }

    public ObservableCollection<AlertRuleRowViewModel> Rows { get; } = [];

    public bool HasRules => Rows.Count > 0;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEditing))]
    public partial AlertRuleEditorViewModel? Editor { get; private set; }

    public bool IsEditing => Editor is not null;

    [RelayCommand]
    private void Add() => Editor = new AlertRuleEditorViewModel(this, null, _catalog(), _formatter());

    internal void BeginEdit(AlertRuleRowViewModel row) =>
        Editor = new AlertRuleEditorViewModel(this, row.Rule, _catalog(), _formatter());

    internal void EndEdit() => Editor = null;

    internal void Save(AlertRuleEditorViewModel editor, AlertRule rule)
    {
        var rules = CloneRules(Value ?? []);
        if (editor.Existing is { } existing && rules.FindIndex(r => r.Id == existing.Id) is var index and >= 0)
        {
            rules[index] = rule;
        }
        else
        {
            rule.Id = NewId(rules);
            rules.Add(rule);
        }

        Editor = null;
        Store(rules);
        Load();
    }

    internal void Delete(AlertRuleRowViewModel row)
    {
        var rules = CloneRules(Value ?? []);
        rules.RemoveAll(r => r.Id == row.Rule.Id);
        if (Editor?.Existing?.Id == row.Rule.Id)
        {
            Editor = null;
        }

        Store(rules);
        Load();
    }

    internal void SetEnabled(AlertRuleRowViewModel row, bool enabled)
    {
        var rules = CloneRules(Value ?? []);
        foreach (var rule in rules)
        {
            if (rule.Id == row.Rule.Id)
            {
                rule.Enabled = enabled;
            }
        }

        Store(rules);
    }

    protected override void Load()
    {
        Rows.Clear();
        var catalog = _catalog();
        var formatter = _formatter();
        foreach (var rule in Value ?? [])
        {
            if (rule is null)
            {
                continue;
            }

            var sensor = SensorChoices.Resolve(catalog, rule.Sensor);
            var summary = (sensor?.Title ?? rule.Sensor) + " " +
                AlertItemViewModel.DescribeCondition(rule, sensor?.Unit, formatter);
            Rows.Add(new AlertRuleRowViewModel(CloneRule(rule), summary, this));
        }

        OnPropertyChanged(nameof(HasRules));
    }

    /// <summary>Errors of one rule ("alerts.rules[2].sensor") show on its row.</summary>
    internal override bool TryAcceptError(string path, string message)
    {
        if (!Owns(path))
        {
            return false;
        }

        const string Prefix = "alerts.rules[";
        if (path.StartsWith(Prefix, StringComparison.Ordinal) && path.IndexOf(']', Prefix.Length) is var end and > 0 &&
            int.TryParse(path.AsSpan(Prefix.Length, end - Prefix.Length), NumberStyles.None, CultureInfo.InvariantCulture,
                out var index) && index < Rows.Count)
        {
            var row = Rows[index];
            row.Error = row.Error is null ? message : row.Error + " " + message;
            return true;
        }

        return base.TryAcceptError(path, message);
    }

    internal override void ClearValidationErrors()
    {
        foreach (var row in Rows)
        {
            row.Error = null;
        }

        base.ClearValidationErrors();
    }

    private static string NewId(List<AlertRule> rules)
    {
        for (var i = rules.Count + 1; ; i++)
        {
            var id = "rule-" + i.ToString(CultureInfo.InvariantCulture);
            if (!rules.Exists(r => r.Id == id))
            {
                return id;
            }
        }
    }

    private static List<AlertRule> CloneRules(List<AlertRule> rules) =>
        [.. rules.Where(static r => r is not null).Select(CloneRule)];

    private static AlertRule CloneRule(AlertRule rule) => new()
    {
        Id = rule.Id,
        Name = rule.Name,
        Enabled = rule.Enabled,
        Sensor = rule.Sensor,
        Condition = rule.Condition,
        Threshold = rule.Threshold,
        DurationSeconds = rule.DurationSeconds,
        Severity = rule.Severity,
    };

    private sealed class RuleListComparer : IEqualityComparer<List<AlertRule>>
    {
        public static RuleListComparer Instance { get; } = new();

        public bool Equals(List<AlertRule>? x, List<AlertRule>? y)
        {
            if (ReferenceEquals(x, y))
            {
                return true;
            }

            if (x is null || y is null || x.Count != y.Count)
            {
                return false;
            }

            for (var i = 0; i < x.Count; i++)
            {
                if (!Same(x[i], y[i]))
                {
                    return false;
                }
            }

            return true;
        }

        public int GetHashCode(List<AlertRule> obj) => obj.Count;

        private static bool Same(AlertRule? a, AlertRule? b) =>
            ReferenceEquals(a, b) || (a is not null && b is not null && a.Id == b.Id && a.Name == b.Name &&
                a.Enabled == b.Enabled && a.Sensor == b.Sensor && a.Condition == b.Condition &&
                a.Threshold.Equals(b.Threshold) && a.DurationSeconds == b.DurationSeconds && a.Severity == b.Severity);
    }
}

/// <summary>Settings → Alerts: the global switches, the rule list with its editor, and the firing and recent alerts.</summary>
public sealed partial class AlertsSectionViewModel : ObservableObject
{
    public AlertsSectionViewModel(IReadOnlyList<SettingField> switches, AlertRulesField rules)
    {
        Switches = switches;
        Rules = rules;
    }

    public IReadOnlyList<SettingField> Switches { get; }

    public AlertRulesField Rules { get; }

    /// <summary>Firing alerts first, then recent ones.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasRecent))]
    public partial IReadOnlyList<AlertItemViewModel> Recent { get; internal set; } = [];

    public bool HasRecent => Recent.Count > 0;

    public IEnumerable<SettingField> Fields => Switches.Append(Rules);

    public int ChangeCount => Fields.Count(static f => f.IsChanged);
}
