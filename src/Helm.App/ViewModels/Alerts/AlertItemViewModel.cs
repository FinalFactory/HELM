using Helm.App.Formatting;
using Helm.Core.Sensors;
using Helm.Runtime;
using Helm.Runtime.Settings;

namespace Helm.App.ViewModels.Alerts;

/// <summary>One alert in the status bar flyout and in Settings → Alerts. Immutable; lists are rebuilt on change.</summary>
public sealed class AlertItemViewModel
{
    private AlertItemViewModel(AlertEvent alert, string sensorName, string valueText, string conditionText,
        string statusText)
    {
        Alert = alert;
        SensorName = sensorName;
        ValueText = valueText;
        ConditionText = conditionText;
        StatusText = statusText;
        StartedText = ValueFormatter.FormatClock(alert.Started);
    }

    public AlertEvent Alert { get; }

    public string RuleName => Alert.RuleName.Length > 0 ? Alert.RuleName : Alert.RuleId;

    public bool IsActive => Alert.IsActive;

    public bool IsCritical => Alert.Severity == AlertSeverity.Critical;

    /// <summary>Firing with warning severity: the amber dot and status.</summary>
    public bool IsActiveWarning => Alert.IsActive && !IsCritical;

    /// <summary>Firing with critical severity: the red dot and status.</summary>
    public bool IsActiveCritical => Alert.IsActive && IsCritical;

    /// <summary>"CRITICAL" or "ALERT": the toast's label.</summary>
    public string SeverityLabel => IsCritical ? "CRITICAL" : "ALERT";

    /// <summary>"CPU · Utilization".</summary>
    public string SensorName { get; }

    /// <summary>The value when the alert started (or ended), in the sensor's unit: "96.4 %".</summary>
    public string ValueText { get; }

    /// <summary>"above 90.0 % for 60 s", or empty when the rule is gone.</summary>
    public string ConditionText { get; }

    public bool HasCondition => ConditionText.Length > 0;

    /// <summary>"14:03:12".</summary>
    public string StartedText { get; }

    /// <summary>"active for 2 min" or "ended 14:05:10".</summary>
    public string StatusText { get; }

    /// <summary>Builds the texts from the catalog (sensor name and unit) and the rule that fired.</summary>
    public static AlertItemViewModel Create(AlertEvent alert, SensorCatalog catalog, ValueFormatter formatter,
        AlertSettings rules, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(alert);
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(formatter);
        ArgumentNullException.ThrowIfNull(rules);

        var rule = rules.Rules.FirstOrDefault(r => r is not null && r.Id == alert.RuleId);
        var sensor = catalog.TryGetSensor(alert.Sensor, out var descriptor) ? descriptor : null;
        var sensorName = sensor is not null
            ? SensorTitle(catalog, sensor)
            : !string.IsNullOrEmpty(alert.Sensor.Value) ? alert.Sensor.Value : rule?.Sensor ?? SensorFormatter.NotAvailable;
        var value = sensor is not null
            ? formatter.Format(new SensorValue(alert.Value), sensor).ToString()
            : formatter.Format(alert.Value, SensorUnit.Count).ToString();
        var condition = rule is null ? "" : DescribeCondition(rule, sensor?.Unit, formatter);
        var status = alert.Ended is { } ended
            ? "ended " + ValueFormatter.FormatClock(ended)
            : "active for " + ValueFormatter.FormatAge(now > alert.Started ? now - alert.Started : TimeSpan.Zero);
        return new AlertItemViewModel(alert, sensorName, value, condition, status);
    }

    /// <summary>"CPU · Utilization": the component's name and the sensor's name.</summary>
    public static string SensorTitle(SensorCatalog catalog, SensorDescriptor sensor)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(sensor);
        return catalog.TryGetComponent(sensor.Component, out var component) && component.Name.Length > 0 &&
            !sensor.Name.StartsWith(component.Name, StringComparison.OrdinalIgnoreCase)
                ? component.Name + " · " + sensor.Name
                : sensor.Name;
    }

    /// <summary>"above 90.0 % for 60 s"; the threshold in the sensor's unit when it is known.</summary>
    public static string DescribeCondition(AlertRule rule, SensorUnit? unit, ValueFormatter formatter)
    {
        ArgumentNullException.ThrowIfNull(rule);
        ArgumentNullException.ThrowIfNull(formatter);
        var threshold = unit is { } u
            ? formatter.Format(rule.Threshold, u).ToString()
            : formatter.Format(rule.Threshold, SensorUnit.Count).ToString();
        return (rule.Condition == AlertCondition.Above ? "above " : "below ") + threshold + " for " +
            ValueFormatter.FormatAge(TimeSpan.FromSeconds(Math.Max(0, rule.DurationSeconds)));
    }
}
