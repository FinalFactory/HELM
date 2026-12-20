using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Helm.App.Formatting;
using Helm.Core.Sensors;

namespace Helm.App.ViewModels.History;

/// <summary>
/// Picks the sensors the History page shows, from the whole catalog: every sensor with history, plus on-demand
/// sensors (recorded while the page shows them). Platform-specific sensors (PSI, system activity, EMI power, thermal
/// pressure) appear here like any other, without special cases.
/// </summary>
public sealed partial class SensorPickerViewModel : ObservableObject
{
    private readonly Action<SensorId> _toggle;
    private IReadOnlyList<SensorOptionViewModel> _all = [];

    internal SensorPickerViewModel(Action<SensorId> toggle) => _toggle = toggle;

    /// <summary>Case-insensitive filter on title and id.</summary>
    [ObservableProperty]
    public partial string FilterText { get; set; } = "";

    /// <summary>The sensors matching the filter, in catalog order.</summary>
    [ObservableProperty]
    public partial IReadOnlyList<SensorOptionViewModel> Items { get; private set; } = [];

    /// <summary>"118 sensors" (or "4 of 118").</summary>
    [ObservableProperty]
    public partial string CountText { get; private set; } = "";

    internal void SetOptions(IReadOnlyList<SensorOptionViewModel> options)
    {
        _all = options;
        ApplyFilter();
    }

    internal void SetShown(Func<SensorId, bool> isShown)
    {
        foreach (var option in _all)
        {
            option.IsShown = isShown(option.Id);
        }
    }

    internal void Toggle(SensorId id) => _toggle(id);

    partial void OnFilterTextChanged(string value) => ApplyFilter();

    private void ApplyFilter()
    {
        var filter = FilterText.Trim();
        Items = filter.Length == 0
            ? _all
            : [.. _all.Where(o => o.Title.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
                o.Id.Value.Contains(filter, StringComparison.OrdinalIgnoreCase))];
        CountText = Items.Count == _all.Count
            ? ValueFormatter.FormatCount(_all.Count) + " sensors"
            : ValueFormatter.FormatCount(Items.Count) + " of " + ValueFormatter.FormatCount(_all.Count);
    }
}

/// <summary>One sensor in the picker.</summary>
public sealed partial class SensorOptionViewModel : ObservableObject
{
    private readonly SensorPickerViewModel _picker;

    internal SensorOptionViewModel(SensorPickerViewModel picker, SensorId id, string title, string detail, IBrush brush)
    {
        _picker = picker;
        Id = id;
        Title = title;
        Detail = detail;
        Brush = brush;
    }

    public SensorId Id { get; }

    /// <summary>"CPU · Total", "NVIDIA GeForce RTX 4090 · Temperature".</summary>
    public string Title { get; }

    /// <summary>Unit, and "on demand" for sensors sampled only while shown.</summary>
    public string Detail { get; }

    public IBrush Brush { get; }

    [ObservableProperty]
    public partial bool IsShown { get; set; }

    [RelayCommand]
    private void Toggle() => _picker.Toggle(Id);
}
