namespace Helm.Core.Sensors;

/// <summary>
/// A sampled value or the explicit absence of one. Sources report "not available" instead of inventing a
/// value; the UI shows a dash for it, never a zero.
/// </summary>
/// <remarks>An unavailable value is stored as <see cref="double.NaN"/>, which no real reading uses.</remarks>
public readonly record struct SensorValue(double Raw)
{
    public static SensorValue Unavailable => new(double.NaN);

    public bool IsAvailable => !double.IsNaN(Raw);

    public bool TryGet(out double value)
    {
        value = Raw;
        return IsAvailable;
    }

    public override string ToString() => IsAvailable ? Raw.ToString(CultureInfo.InvariantCulture) : "n/a";
}
