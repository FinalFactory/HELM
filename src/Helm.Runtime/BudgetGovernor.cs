namespace Helm.Runtime;

/// <summary>
/// Keeps the background collector within its budget (spec section 10, self-accounting:
/// <see cref="Settings.CollectionSettings.CpuBudgetPercent"/> and
/// <see cref="Settings.CollectionSettings.MemoryBudgetMegabytes"/>). Once a minute it compares the average CPU of the
/// last minute with the budget: two minutes in a row more than 20 % over the budget while no window is open double
/// the background sampling interval (up to <see cref="MaxBackgroundInterval"/>), and ten minutes in a row under 60 %
/// of the budget halve it again. Private memory over its budget is reported; nothing is done about it automatically.
/// </summary>
/// <remarks>
/// Pure logic over the clock and the readings it is given, so it is tested with a fake clock and fake CPU readings.
/// Thread-safe.
/// </remarks>
public sealed class BudgetGovernor
{
    /// <summary>How often the budget is checked; also the length of one "minute" of the rules.</summary>
    public static readonly TimeSpan CheckInterval = TimeSpan.FromMinutes(1);

    /// <summary>Over the budget by more than this factor counts as over.</summary>
    public const double OverFactor = 1.2;

    /// <summary>Below this share of the budget counts as comfortably under.</summary>
    public const double UnderFactor = 0.6;

    /// <summary>Consecutive minutes over the budget before the interval doubles.</summary>
    public const int MinutesOverToSlowDown = 2;

    /// <summary>Consecutive minutes under <see cref="UnderFactor"/> of the budget before the interval halves again.</summary>
    public const int MinutesUnderToSpeedUp = 10;

    /// <summary>The background interval is never stretched beyond this (unless the setting itself is longer).</summary>
    public static readonly TimeSpan MaxBackgroundInterval = TimeSpan.FromSeconds(60);

    private readonly Lock _lock = new();
    private readonly TimeProvider _time;
    private long _lastCheck;
    private long _backgroundSince;
    private bool _interactive = true;
    private int _minutesOver;
    private int _minutesUnder;
    private int _factor = 1;
    private string? _cpuMessage;
    private string? _memoryMessage;

    public BudgetGovernor(TimeProvider? timeProvider = null)
    {
        _time = timeProvider ?? TimeProvider.System;
        _lastCheck = _time.GetTimestamp();
        _backgroundSince = _lastCheck;
    }

    /// <summary>How many times the configured background interval is stretched (1 = not at all).</summary>
    public int Factor
    {
        get
        {
            lock (_lock)
            {
                return _factor;
            }
        }
    }

    /// <summary>What the governor did or found, for <see cref="IHelmSession.Diagnostics"/> (empty when within budget).</summary>
    public IReadOnlyList<string> Messages
    {
        get
        {
            lock (_lock)
            {
                return (_cpuMessage, _memoryMessage) switch
                {
                    (null, null) => [],
                    ({ } cpu, null) => [cpu],
                    (null, { } memory) => [memory],
                    var (cpu, memory) => [cpu!, memory!],
                };
            }
        }
    }

    /// <summary>Whether a check is due (cheap; the sampling thread asks this every tick).</summary>
    public bool IsCheckDue
    {
        get
        {
            lock (_lock)
            {
                return _time.GetElapsedTime(_lastCheck) >= CheckInterval;
            }
        }
    }

    /// <summary>
    /// The background interval to use: <paramref name="configured"/> times <see cref="Factor"/>, at most
    /// <see cref="MaxBackgroundInterval"/> (or <paramref name="configured"/> when that is longer already).
    /// </summary>
    public TimeSpan BackgroundInterval(TimeSpan configured) => BackgroundIntervalFor(configured, Factor);

    /// <summary>A window became visible or hidden. Minutes with a window open do not count.</summary>
    public void SetInteractive(bool interactive)
    {
        lock (_lock)
        {
            if (_interactive == interactive)
            {
                return;
            }

            _interactive = interactive;
            _minutesOver = 0;
            _minutesUnder = 0;
            if (!interactive)
            {
                _backgroundSince = _time.GetTimestamp();
            }
        }
    }

    /// <summary>
    /// One check with the collector's average CPU over the last minute (percent of one core, NaN when unknown) and
    /// its private memory. Returns true when <see cref="Factor"/> changed (the caller applies the new interval).
    /// </summary>
    public bool Check(double cpuPercentOfOneCore, ulong privateBytes, double cpuBudgetPercent, int memoryBudgetMegabytes,
        TimeSpan configuredBackgroundInterval)
    {
        lock (_lock)
        {
            var now = _time.GetTimestamp();
            _lastCheck = now;
            _memoryMessage = memoryBudgetMegabytes > 0 && privateBytes > (ulong)memoryBudgetMegabytes << 20
                ? string.Create(CultureInfo.InvariantCulture,
                    $"Collector private memory {privateBytes / 1048576.0:0.0} MiB is over its budget of {memoryBudgetMegabytes} MiB.")
                : null;

            // Only whole minutes in the background count: the one-minute CPU average lags behind a window closing.
            if (_interactive || _time.GetElapsedTime(_backgroundSince, now) < CheckInterval ||
                !double.IsFinite(cpuPercentOfOneCore) || !(cpuBudgetPercent > 0))
            {
                return false;
            }

            var before = _factor;
            if (cpuPercentOfOneCore > cpuBudgetPercent * OverFactor)
            {
                _minutesUnder = 0;
                if (++_minutesOver >= MinutesOverToSlowDown)
                {
                    _minutesOver = 0;
                    if (BackgroundIntervalFor(configuredBackgroundInterval, _factor) <
                        BackgroundIntervalFor(configuredBackgroundInterval, _factor * 2))
                    {
                        _factor *= 2;
                    }

                    _cpuMessage = CpuMessage(cpuPercentOfOneCore, cpuBudgetPercent, configuredBackgroundInterval);
                }
            }
            else if (cpuPercentOfOneCore < cpuBudgetPercent * UnderFactor)
            {
                _minutesOver = 0;
                if (_factor > 1 && ++_minutesUnder >= MinutesUnderToSpeedUp)
                {
                    _minutesUnder = 0;
                    _factor /= 2;
                    _cpuMessage = _factor > 1
                        ? CpuMessage(cpuPercentOfOneCore, cpuBudgetPercent, configuredBackgroundInterval)
                        : null;
                }
            }
            else
            {
                _minutesOver = 0;
                _minutesUnder = 0;
            }

            return _factor != before;
        }
    }

    private string CpuMessage(double cpu, double budget, TimeSpan configured) => string.Create(
        CultureInfo.InvariantCulture,
        $"Collector over its CPU budget ({cpu:0.00} % > {budget:0.00} %): background sampling slowed to " +
        $"{BackgroundIntervalFor(configured, _factor).TotalSeconds:0} s.");

    private static TimeSpan BackgroundIntervalFor(TimeSpan configured, int factor)
    {
        var stretched = configured * factor;
        var limit = configured > MaxBackgroundInterval ? configured : MaxBackgroundInterval;
        return stretched > limit ? limit : stretched;
    }
}
