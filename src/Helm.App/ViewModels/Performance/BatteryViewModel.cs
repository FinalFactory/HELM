using CommunityToolkit.Mvvm.ComponentModel;
using Helm.Core.Sensors;

namespace Helm.App.ViewModels.Performance;

/// <summary>
/// One battery or UPS on the Power page: charge as a headline with a bar, charging state from the sign of its power
/// (negative = delivering), power, time remaining, and every further sensor it reports.
/// </summary>
public sealed partial class BatteryViewModel : ObservableObject
{
    /// <summary>Below this many watts either way the battery counts as idle (neither charging nor discharging).</summary>
    private const double IdleWatts = 0.05;

    private const double LowPercent = 20;
    private const double CriticalPercent = 10;

    private readonly PageFormatter _formatter;

    public BatteryViewModel(string name, SensorDescriptor? level, SensorDescriptor? power,
        SensorDescriptor? timeRemaining, IReadOnlyList<SensorRowViewModel> others, PageFormatter formatter)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(others);
        ArgumentNullException.ThrowIfNull(formatter);
        Name = name;
        Level = level;
        Power = power;
        TimeRemaining = timeRemaining;
        Others = others;
        _formatter = formatter;
    }

    public string Name { get; }

    public SensorDescriptor? Level { get; }

    public SensorDescriptor? Power { get; }

    public SensorDescriptor? TimeRemaining { get; }

    /// <summary>Further sensors of the battery (energy, voltage, design capacity, …).</summary>
    public IReadOnlyList<SensorRowViewModel> Others { get; }

    public bool HasOthers => Others.Count > 0;

    [ObservableProperty]
    public partial string LevelValue { get; private set; } = SensorFormatter.NotAvailable;

    [ObservableProperty]
    public partial string LevelUnit { get; private set; } = "";

    [ObservableProperty]
    public partial double LevelFraction { get; private set; }

    /// <summary>Charge below 20 %: the bar turns to the warning colour (quiet until something is wrong).</summary>
    [ObservableProperty]
    public partial bool IsLow { get; private set; }

    /// <summary>Charge below 10 %: critical colour.</summary>
    [ObservableProperty]
    public partial bool IsCritical { get; private set; }

    /// <summary>"charging", "discharging", "idle", or a dash when the power is unknown.</summary>
    [ObservableProperty]
    public partial string StateText { get; private set; } = SensorFormatter.NotAvailable;

    [ObservableProperty]
    public partial string PowerText { get; private set; } = SensorFormatter.NotAvailable;

    [ObservableProperty]
    public partial string TimeText { get; private set; } = SensorFormatter.NotAvailable;

    public void Update(SensorSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var level = Read(snapshot, Level);
        var formatted = _formatter.Format(level, Level);
        LevelValue = formatted.Number;
        LevelUnit = formatted.Unit;
        LevelFraction = level.TryGet(out var percent) ? Math.Clamp(percent / 100, 0, 1) : 0;
        IsCritical = level.IsAvailable && percent < CriticalPercent;
        IsLow = level.IsAvailable && percent < LowPercent && !IsCritical;

        var power = Read(snapshot, Power);
        PowerText = _formatter.Format(power, Power).ToString();
        StateText = !power.TryGet(out var watts) ? SensorFormatter.NotAvailable
            : watts < -IdleWatts ? "discharging"
            : watts > IdleWatts ? "charging"
            : "idle";
        TimeText = _formatter.Format(Read(snapshot, TimeRemaining), TimeRemaining).ToString();
        foreach (var row in Others)
        {
            row.Refresh(snapshot[row.Sensor], _formatter);
        }
    }

    private static SensorValue Read(SensorSnapshot snapshot, SensorDescriptor? sensor) =>
        sensor is null ? SensorValue.Unavailable : snapshot[sensor];
}

/// <summary>One measured power draw that counts towards the Power page's total (CPU package, GPU board).</summary>
public sealed partial class PowerSourceViewModel(string label, SensorDescriptor sensor, Avalonia.Media.IBrush fill)
    : ObservableObject
{
    /// <summary>What draws the power ("CPU package", the GPU's name).</summary>
    public string Label { get; } = label;

    public SensorDescriptor Sensor { get; } = sensor;

    public Avalonia.Media.IBrush Fill { get; } = fill;

    [ObservableProperty]
    public partial string Value { get; private set; } = SensorFormatter.NotAvailable;

    /// <summary>Share of the measured total, 0–1.</summary>
    [ObservableProperty]
    public partial double Fraction { get; private set; }

    /// <summary>Updates the text and returns the watts (NaN when unavailable).</summary>
    public double Update(SensorSnapshot snapshot, PageFormatter formatter)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(formatter);
        var value = snapshot[Sensor];
        Value = formatter.Format(value, Sensor).ToString();
        return value.Raw;
    }

    internal void SetShare(double watts, double total) =>
        Fraction = double.IsNaN(watts) || !(total > 0) ? 0 : Math.Clamp(watts / total, 0, 1);
}
