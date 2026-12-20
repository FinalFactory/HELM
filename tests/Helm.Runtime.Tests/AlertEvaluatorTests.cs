using Helm.Core.Sensors;
using Helm.Runtime.Settings;
using Helm.Runtime.Tests.Fakes;

namespace Helm.Runtime.Tests;

public sealed class AlertEvaluatorTests : IDisposable
{
    private readonly FakeTimeProvider _time = new();
    private readonly FakeProvider _provider = new("test", "cpu", "utilization", "other");
    private readonly SensorSampler _sampler;
    private readonly AlertEvaluator _alerts;
    private readonly List<AlertEvent> _changes = [];

    public AlertEvaluatorTests()
    {
        _provider.Roles[0] = SensorRole.CpuTotalUtilization;
        _sampler = new SensorSampler([_provider], null, _time);
        _alerts = new AlertEvaluator(_time);
        _alerts.AlertChanged += _changes.Add;
        _sampler.AddSink(_alerts);
    }

    public void Dispose() => _sampler.Dispose();

    private static AlertSettings Rules(params AlertRule[] rules) => new() { Rules = [.. rules] };

    private static AlertRule CpuOver(double threshold, int seconds, string sensor = "cpu/utilization") => new()
    {
        Id = "cpu", Name = "CPU busy", Sensor = sensor, Condition = AlertCondition.Above, Threshold = threshold,
        DurationSeconds = seconds,
    };

    /// <summary>One tick, one second after the previous one, with the given CPU value.</summary>
    private void Tick(double value)
    {
        _provider.Set(0, value);
        _sampler.SampleOnce();
        _time.AdvanceSeconds(1);
    }

    [Fact]
    public void Alert_starts_only_after_the_condition_held_for_the_duration()
    {
        _alerts.Configure(Rules(CpuOver(90, 3)));

        Tick(95); // t=0: starts holding
        Tick(95); // t=1
        Tick(95); // t=2
        Assert.Empty(_changes);
        Tick(96); // t=3: held for 3 s

        var alert = Assert.Single(_changes);
        Assert.True(alert.IsActive);
        Assert.Equal("cpu", alert.RuleId);
        Assert.Equal("CPU busy", alert.RuleName);
        Assert.Equal(new SensorId("cpu/utilization"), alert.Sensor);
        Assert.Equal(96, alert.Value);
        Assert.Equal(FakeTimeProvider.Epoch.AddSeconds(3), alert.Started);
        Assert.Same(alert, Assert.Single(_alerts.Events));
    }

    [Fact]
    public void Alerts_carry_the_rule_severity()
    {
        var rule = CpuOver(90, 0);
        rule.Severity = AlertSeverity.Critical;
        _alerts.Configure(Rules(rule));

        Tick(95);
        Tick(10);

        Assert.Equal(2, _changes.Count);
        Assert.All(_changes, static a => Assert.Equal(AlertSeverity.Critical, a.Severity));
        Assert.Equal(AlertSeverity.Warning, CpuOver(1, 1).Severity);
    }

    [Fact]
    public void A_dip_restarts_the_duration()
    {
        _alerts.Configure(Rules(CpuOver(90, 2)));

        Tick(95);
        Tick(95);
        Tick(50); // dip
        Tick(95);
        Tick(95);
        Assert.Empty(_changes);
        Tick(95);

        Assert.Single(_changes);
    }

    [Fact]
    public void Alert_ends_at_the_first_tick_the_condition_stops_holding()
    {
        _alerts.Configure(Rules(CpuOver(90, 0)));

        Tick(95);
        Tick(97);
        Tick(80);

        Assert.Equal(2, _changes.Count);
        var ended = _changes[1];
        Assert.False(ended.IsActive);
        Assert.Equal(80, ended.Value);
        Assert.Equal(FakeTimeProvider.Epoch, ended.Started);
        Assert.Equal(FakeTimeProvider.Epoch.AddSeconds(2), ended.Ended);
        Assert.Same(ended, Assert.Single(_alerts.Events));
    }

    [Fact]
    public void Unavailable_values_never_fire_and_end_a_firing_alert()
    {
        _alerts.Configure(Rules(CpuOver(90, 0), new AlertRule
        {
            Id = "low", Name = "Low", Sensor = "cpu/utilization", Condition = AlertCondition.Below, Threshold = 10,
            DurationSeconds = 0,
        }));

        Tick(95);
        Tick(double.NaN);

        Assert.Equal(2, _changes.Count);
        Assert.All(_changes, c => Assert.Equal("cpu", c.RuleId));
        Assert.False(_changes[1].IsActive);
        Assert.True(double.IsNaN(_changes[1].Value));
    }

    [Fact]
    public void Below_condition_fires_under_the_threshold()
    {
        _alerts.Configure(Rules(new AlertRule
        {
            Id = "idle", Name = "Idle", Sensor = "cpu/utilization", Condition = AlertCondition.Below, Threshold = 5,
            DurationSeconds = 1,
        }));

        Tick(5); // equal is not below
        Tick(4);
        Tick(3);

        var alert = Assert.Single(_changes);
        Assert.Equal(3, alert.Value);
    }

    [Fact]
    public void Role_references_resolve_against_the_catalog()
    {
        _alerts.Configure(Rules(CpuOver(90, 0, "role:CpuTotalUtilization")));

        Tick(99);

        Assert.Equal(new SensorId("cpu/utilization"), Assert.Single(_changes).Sensor);
    }

    [Fact]
    public void Unknown_sensors_and_disabled_rules_never_fire()
    {
        var disabled = CpuOver(90, 0);
        disabled.Enabled = false;
        _alerts.Configure(Rules(CpuOver(90, 0, "gpu/0/utilization"), disabled,
            CpuOver(90, 0, "role:GpuTemperature")));

        Tick(99);
        Tick(99);

        Assert.Empty(_changes);
    }

    [Fact]
    public void Alerts_switched_off_globally_end_firing_ones()
    {
        _alerts.Configure(Rules(CpuOver(90, 0)));
        Tick(99);

        _alerts.Configure(new AlertSettings { Enabled = false, Rules = [CpuOver(90, 0)] });
        Tick(99);

        Assert.Equal(2, _changes.Count);
        Assert.False(_changes[1].IsActive);
    }

    [Fact]
    public void Reconfiguring_with_the_same_rule_keeps_its_state()
    {
        _alerts.Configure(Rules(CpuOver(90, 2)));
        Tick(99);
        Tick(99);

        _alerts.Configure(Rules(CpuOver(90, 2), new AlertRule { Id = "x", Name = "x", Sensor = "a/b" }));
        Tick(99);

        // Held since t=0, so it fires at t=2 although the configuration changed at t=2.
        Assert.Single(_changes);
    }

    [Fact]
    public void Changing_a_rule_ends_its_firing_alert()
    {
        _alerts.Configure(Rules(CpuOver(90, 0)));
        Tick(99);

        _alerts.Configure(Rules(CpuOver(99.5, 0)));
        Tick(99);

        Assert.Equal(2, _changes.Count);
        Assert.False(_changes[1].IsActive);
    }

    [Fact]
    public void Events_are_newest_first_and_bounded()
    {
        _alerts.Configure(Rules(CpuOver(90, 0)));
        for (var i = 0; i < AlertEvaluator.MaxEvents + 20; i++)
        {
            Tick(95);
            Tick(10);
        }

        Tick(95);

        var events = _alerts.Events;
        Assert.Equal(AlertEvaluator.MaxEvents, events.Count);
        Assert.True(events[0].IsActive);
        Assert.All(events.Skip(1), e => Assert.False(e.IsActive));
        Assert.True(events.Zip(events.Skip(1)).All(p => p.First.Started > p.Second.Started));
    }

    [Fact]
    public void A_tick_without_state_change_allocates_nothing()
    {
        var rules = Enumerable.Range(0, 20).Select(i => CpuOver(90 + i % 5, i % 3)).ToList();
        for (var i = 0; i < rules.Count; i++)
        {
            rules[i].Id = "r" + i.ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (i % 2 == 0)
            {
                rules[i].Sensor = "role:CpuTotalUtilization";
            }
        }

        _alerts.Configure(new AlertSettings { Rules = rules });
        _provider.Set(1, 1);
        for (var i = 0; i < 50; i++)
        {
            Tick(99); // every rule fires during warm-up, then stays firing
        }

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 200; i++)
        {
            _sampler.SampleOnce();
            _time.AdvanceSeconds(1);
        }

        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(20, _alerts.Events.Count(e => e.IsActive));
        Assert.Equal(0, allocated);
    }
}
