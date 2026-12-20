using System.Collections.ObjectModel;
using System.Globalization;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Helm.App.Formatting;
using Helm.Runtime.Settings;

namespace Helm.App.ViewModels.Settings;

/// <summary>An on/off setting (a switch).</summary>
public sealed partial class ToggleField(string path, string label, string? description, Func<HelmSettings, bool> get,
    Action<HelmSettings, bool> set) : SettingField<bool>(path, label, description, get, set)
{
    [ObservableProperty]
    public partial bool IsOn { get; set; }

    protected override void Load() => IsOn = Value;

    partial void OnIsOnChanged(bool value)
    {
        if (!IsLoading)
        {
            Store(value);
        }
    }
}

/// <summary>One option of a <see cref="ChoiceField"/> (a segment of a segmented control).</summary>
public sealed partial class ChoiceOption(object value, string label, Action<ChoiceOption> select) : ObservableObject
{
    public object Value { get; } = value;

    public string Label { get; } = label;

    [ObservableProperty]
    public partial bool IsSelected { get; set; }

    /// <summary>First and last segment, for the rounded outer corners.</summary>
    public bool IsFirst { get; init; }

    public bool IsLast { get; init; }

    [RelayCommand]
    private void Select() => select(this);
}

/// <summary>A choice between a few named values (an enum), shown as a segmented control.</summary>
public sealed class ChoiceField : SettingField<object>
{
    private ChoiceField(string path, string label, string? description, Func<HelmSettings, object> get,
        Action<HelmSettings, object> set, IReadOnlyList<(object Value, string Label)> options)
        : base(path, label, description, get, set)
    {
        var list = new List<ChoiceOption>(options.Count);
        for (var i = 0; i < options.Count; i++)
        {
            list.Add(new ChoiceOption(options[i].Value, options[i].Label, Select)
            {
                IsFirst = i == 0,
                IsLast = i == options.Count - 1,
            });
        }

        Options = list;
    }

    public IReadOnlyList<ChoiceOption> Options { get; }

    public static ChoiceField Create<T>(string path, string label, string? description, Func<HelmSettings, T> get,
        Action<HelmSettings, T> set, params (T Value, string Label)[] options)
        where T : struct, Enum
    {
        ArgumentNullException.ThrowIfNull(get);
        ArgumentNullException.ThrowIfNull(set);
        ArgumentNullException.ThrowIfNull(options);
        return new ChoiceField(path, label, description, s => get(s), (s, v) => set(s, (T)v),
            [.. options.Select(static o => ((object)o.Value, o.Label))]);
    }

    /// <summary>The selected option's label.</summary>
    public string? SelectedLabel => Options.FirstOrDefault(static o => o.IsSelected)?.Label;

    public void Select(ChoiceOption option)
    {
        ArgumentNullException.ThrowIfNull(option);
        Mark(option.Value);
        Store(option.Value);
    }

    protected override void Load() => Mark(Value);

    private void Mark(object value)
    {
        foreach (var option in Options)
        {
            option.IsSelected = option.Value.Equals(value);
        }

        OnPropertyChanged(nameof(SelectedLabel));
    }
}

/// <summary>A number typed as text, with its unit after the box and an optional live hint ("= 10 min").</summary>
public sealed partial class NumberField : SettingField<double>
{
    private readonly bool _integer;
    private readonly Func<HelmSettings, string>? _hint;

    private NumberField(string path, string label, string? description, Func<HelmSettings, double> get,
        Action<HelmSettings, double> set, string unit, bool integer, Func<HelmSettings, string>? hint)
        : base(path, label, description, get, set)
    {
        Unit = unit;
        _integer = integer;
        _hint = hint;
    }

    public static NumberField Whole(string path, string label, string? description, Func<HelmSettings, int> get,
        Action<HelmSettings, int> set, string unit, Func<HelmSettings, string>? hint = null)
    {
        ArgumentNullException.ThrowIfNull(get);
        ArgumentNullException.ThrowIfNull(set);
        return new NumberField(path, label, description, s => get(s), (s, v) => set(s, (int)v), unit, true, hint);
    }

    public static NumberField Fractional(string path, string label, string? description, Func<HelmSettings, double> get,
        Action<HelmSettings, double> set, string unit, Func<HelmSettings, string>? hint = null) =>
        new(path, label, description, get, set, unit, false, hint);

    /// <summary>Unit shown after the box ("ms", "MiB", "%").</summary>
    public string Unit { get; }

    [ObservableProperty]
    public partial string Text { get; set; } = "";

    /// <summary>A derived fact shown after the unit, for example the span of a history tier.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasHint))]
    public partial string Hint { get; private set; } = "";

    public bool HasHint => Hint.Length > 0;

    protected override void Load()
    {
        Text = Value.ToString(_integer ? "0" : "0.###", CultureInfo.InvariantCulture);
        Hint = _hint?.Invoke(Edited) ?? "";
    }

    partial void OnTextChanged(string value)
    {
        if (IsLoading)
        {
            return;
        }

        if (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) ||
            !double.IsFinite(number))
        {
            Commit(_integer ? "Enter a whole number." : "Enter a number.");
            return;
        }

        if (_integer && (number != Math.Floor(number) || number is < int.MinValue or > int.MaxValue))
        {
            Commit("Enter a whole number.");
            return;
        }

        Store(number);
        Hint = _hint?.Invoke(Edited) ?? "";
    }
}

/// <summary>Free text, such as a directory.</summary>
public sealed partial class TextField(string path, string label, string? description, Func<HelmSettings, string> get,
    Action<HelmSettings, string> set, string placeholder = "")
    : SettingField<string>(path, label, description, get, set, StringComparer.Ordinal)
{
    public string Placeholder { get; } = placeholder;

    [ObservableProperty]
    public partial string Text { get; set; } = "";

    protected override void Load() => Text = Value;

    partial void OnTextChanged(string value)
    {
        if (!IsLoading)
        {
            Store(value);
        }
    }
}

/// <summary>A <c>#RRGGBB</c> colour with a swatch of the colour typed.</summary>
public sealed partial class ColorField(string path, string label, string? description, Func<HelmSettings, string> get,
    Action<HelmSettings, string> set)
    : SettingField<string>(path, label, description, get, set, StringComparer.OrdinalIgnoreCase)
{
    [ObservableProperty]
    public partial string Text { get; set; } = "";

    /// <summary>The colour typed, or transparent while the text is not a colour.</summary>
    [ObservableProperty]
    public partial IBrush Swatch { get; private set; } = Brushes.Transparent;

    protected override void Load()
    {
        Text = Value;
        UpdateSwatch();
    }

    partial void OnTextChanged(string value)
    {
        UpdateSwatch();
        if (!IsLoading)
        {
            Store(value.Trim());
        }
    }

    private void UpdateSwatch() =>
        Swatch = SettingsValidator.IsColor(Text.Trim()) && Color.TryParse(Text.Trim(), out var color)
            ? MetricPalette.Brush(color)
            : Brushes.Transparent;
}

/// <summary>One entry of an <see cref="OrderedListField"/>.</summary>
public sealed partial class OrderedItemViewModel(string key, string label, OrderedListField owner) : ObservableObject
{
    public string Key { get; } = key;

    public string Label { get; } = label;

    [ObservableProperty]
    public partial bool IsIncluded { get; set; }

    [ObservableProperty]
    public partial bool CanMoveUp { get; internal set; }

    [ObservableProperty]
    public partial bool CanMoveDown { get; internal set; }

    /// <summary>The group of a grouped list ("Memory"), null in an ungrouped one.</summary>
    public string? Group { get; init; }

    /// <summary>A heading shown above this entry: "SHOWN" over the included block, a group over hidden entries.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasHeader))]
    public partial string? Header { get; internal set; }

    public bool HasHeader => Header is not null;

    partial void OnIsIncludedChanged(bool value) => owner.ItemToggled(this);

    [RelayCommand]
    private void MoveUp() => owner.Move(this, -1);

    [RelayCommand]
    private void MoveDown() => owner.Move(this, +1);
}

/// <summary>
/// An ordered selection from known keys, such as the Overview tiles or the process columns: each entry can be switched
/// on and moved. Keys in the settings that this version does not know stay in the list, so nothing is lost. A grouped
/// list (the process columns) shows the included entries first, in their order under "Shown", and the others below
/// under their group in the known order; switching an entry on or off moves it between the two.
/// </summary>
public sealed class OrderedListField : SettingField<List<string>>
{
    /// <summary>Heading of the included block of a grouped list.</summary>
    public const string ShownHeader = "Shown";

    private readonly IReadOnlyList<(string Key, string Label)> _known;
    private readonly Func<string, string?>? _groupOf;
    private bool _updating;

    public OrderedListField(string path, string label, string? description, Func<HelmSettings, List<string>> get,
        Action<HelmSettings, List<string>> set, IReadOnlyList<(string Key, string Label)> known,
        Func<string, string?>? groupOf = null)
        : base(path, label, description, get, set, ListComparer.Instance, static list => [.. list])
    {
        ArgumentNullException.ThrowIfNull(known);
        _known = known;
        _groupOf = groupOf;
    }

    /// <summary>Whether entries are grouped (<see cref="OrderedItemViewModel.Group"/>).</summary>
    public bool IsGrouped => _groupOf is not null;

    public ObservableCollection<OrderedItemViewModel> Items { get; } = [];

    /// <summary>Included keys in order, as stored.</summary>
    public IReadOnlyList<string> SelectedKeys => [.. Items.Where(static i => i.IsIncluded).Select(static i => i.Key)];

    protected override void Load()
    {
        _updating = true;
        try
        {
            Items.Clear();
            var included = Value ?? [];
            foreach (var key in included)
            {
                if (Items.Any(i => string.Equals(i.Key, key, StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }

                var label = _known.FirstOrDefault(k => string.Equals(k.Key, key, StringComparison.OrdinalIgnoreCase)).Label;
                Items.Add(new OrderedItemViewModel(key, label ?? key, this) { IsIncluded = true, Group = _groupOf?.Invoke(key) });
            }

            foreach (var (key, label) in _known)
            {
                if (!Items.Any(i => string.Equals(i.Key, key, StringComparison.OrdinalIgnoreCase)))
                {
                    Items.Add(new OrderedItemViewModel(key, label, this) { IsIncluded = false, Group = _groupOf?.Invoke(key) });
                }
            }
        }
        finally
        {
            _updating = false;
        }

        UpdateMoves();
    }

    internal void ItemToggled(OrderedItemViewModel item)
    {
        if (_updating || IsLoading)
        {
            return;
        }

        if (IsGrouped)
        {
            // Switched on: the end of the shown block; switched off: back to its group.
            var index = Items.IndexOf(item);
            var target = item.IsIncluded ? Items.Count(static i => i.IsIncluded) - 1 : HiddenPosition(item);
            if (index >= 0 && target != index)
            {
                Items.Move(index, target);
            }

            UpdateMoves();
        }

        Store([.. SelectedKeys]);
    }

    /// <summary>Where a hidden entry goes: among the hidden ones (the list without it), before the first that comes later in the known order.</summary>
    private int HiddenPosition(OrderedItemViewModel item)
    {
        var rank = KnownRank(item.Key);
        var position = 0;
        foreach (var other in Items)
        {
            if (ReferenceEquals(other, item))
            {
                continue;
            }

            if (other.IsIncluded || KnownRank(other.Key) < rank)
            {
                position++;
            }
        }

        return position;
    }

    private int KnownRank(string key)
    {
        for (var i = 0; i < _known.Count; i++)
        {
            if (string.Equals(_known[i].Key, key, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }

        return _known.Count;
    }

    internal void Move(OrderedItemViewModel item, int delta)
    {
        var index = Items.IndexOf(item);
        var target = index + delta;
        if (index < 0 || target < 0 || target >= Items.Count)
        {
            return;
        }

        Items.Move(index, target);
        UpdateMoves();
        Store([.. SelectedKeys]);
    }

    private void UpdateMoves()
    {
        if (!IsGrouped)
        {
            for (var i = 0; i < Items.Count; i++)
            {
                Items[i].CanMoveUp = i > 0;
                Items[i].CanMoveDown = i < Items.Count - 1;
            }

            return;
        }

        // Only the shown block has an order; hidden entries sit in their groups.
        var shown = Items.Count(static i => i.IsIncluded);
        string? group = null;
        for (var i = 0; i < Items.Count; i++)
        {
            var item = Items[i];
            item.CanMoveUp = item.IsIncluded && i > 0;
            item.CanMoveDown = item.IsIncluded && i < shown - 1;
            if (item.IsIncluded)
            {
                item.Header = i == 0 ? ShownHeader : null;
                continue;
            }

            item.Header = i == shown || !string.Equals(item.Group, group, StringComparison.Ordinal) ? item.Group ?? "" : null;
            group = item.Group;
        }
    }

    private sealed class ListComparer : IEqualityComparer<List<string>>
    {
        public static ListComparer Instance { get; } = new();

        public bool Equals(List<string>? x, List<string>? y) =>
            ReferenceEquals(x, y) || (x is not null && y is not null && x.SequenceEqual(y, StringComparer.Ordinal));

        public int GetHashCode(List<string> obj) => obj.Count;
    }
}

/// <summary>Builds hint texts for fields from the shared formatter.</summary>
internal static class FieldHints
{
    /// <summary>"span 10 min" for a history tier of <paramref name="resolutionSeconds"/> × <paramref name="buckets"/>.</summary>
    public static string TierSpan(int resolutionSeconds, int buckets) =>
        resolutionSeconds > 0 && buckets > 0
            ? "span " + ValueFormatter.FormatAge(TimeSpan.FromSeconds((double)resolutionSeconds * buckets))
            : "";
}
