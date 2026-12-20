using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Helm.App.ViewModels.Settings;

/// <summary>An entry of the settings section list (Modules, Collection, History, …) and the content it shows.</summary>
public sealed partial class SettingsSectionViewModel : ObservableObject
{
    private readonly Action<SettingsSectionViewModel> _select;
    private readonly Func<int> _countChanges;

    public SettingsSectionViewModel(string key, string title, string description, object content,
        PendingChangesViewModel? changes, Func<int> countChanges, Action<SettingsSectionViewModel> select)
    {
        ArgumentNullException.ThrowIfNull(content);
        ArgumentNullException.ThrowIfNull(countChanges);
        ArgumentNullException.ThrowIfNull(select);
        Key = key;
        Title = title;
        Description = description;
        Content = content;
        Changes = changes;
        _countChanges = countChanges;
        _select = select;
    }

    public string Key { get; }

    public string Title { get; }

    /// <summary>Upper-case micro label for the section header.</summary>
    public string Label => Title.ToUpperInvariant();

    public string Description { get; }

    /// <summary>The section's view model: <see cref="ModulesViewModel"/>, <see cref="FormSectionViewModel"/>, ….</summary>
    public object Content { get; }

    /// <summary>The Apply bar of this section, or null for read-only sections (About).</summary>
    public PendingChangesViewModel? Changes { get; }

    [ObservableProperty]
    public partial bool IsSelected { get; set; }

    /// <summary>Edited settings in this section that are not applied yet.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasChanges), nameof(ChangeCountText))]
    public partial int ChangeCount { get; private set; }

    public bool HasChanges => ChangeCount > 0;

    public string ChangeCountText => ChangeCount.ToString(CultureInfo.InvariantCulture);

    public void RefreshChangeCount() => ChangeCount = _countChanges();

    [RelayCommand]
    private void Select() => _select(this);
}

/// <summary>A titled group of fields inside a form section ("Sampling", "Time axis").</summary>
public sealed class SettingGroupViewModel(string title, IReadOnlyList<SettingField> fields)
{
    /// <summary>Upper-case micro label.</summary>
    public string Title { get; } = title.ToUpperInvariant();

    public IReadOnlyList<SettingField> Fields { get; } = fields;
}

/// <summary>A form section (Collection, History, Display, Diagnosis): groups of fields over the shared draft.</summary>
public sealed class FormSectionViewModel(string note, IReadOnlyList<SettingGroupViewModel> groups)
{
    /// <summary>A short note at the top of the section, or empty.</summary>
    public string Note { get; } = note;

    public bool HasNote => Note.Length > 0;

    public IReadOnlyList<SettingGroupViewModel> Groups { get; } = groups;

    public IEnumerable<SettingField> Fields => Groups.SelectMany(static g => g.Fields);

    public int ChangeCount => Fields.Count(static f => f.IsChanged);
}
