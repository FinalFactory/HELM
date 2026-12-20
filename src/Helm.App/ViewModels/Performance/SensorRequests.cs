using Helm.Core.Sensors;
using Helm.Runtime;

namespace Helm.App.ViewModels.Performance;

/// <summary>
/// The on-demand sensors (<see cref="SensorCost.High"/>) a page wants sampled. A page keeps its wish list across
/// visibility changes, but holds the session's request tokens only while it is visible (<see cref="SetActive"/>), so a
/// hidden page never keeps an expensive sensor running. UI thread only.
/// </summary>
public sealed class SensorRequests : IDisposable
{
    private readonly IHelmSession _session;
    private readonly Dictionary<SensorId, IDisposable?> _requests = [];
    private bool _active;
    private bool _disposed;

    public SensorRequests(IHelmSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        _session = session;
    }

    /// <summary>Sensors on the wish list, requested or not.</summary>
    public IReadOnlyCollection<SensorId> Wanted => _requests.Keys;

    /// <summary>How many request tokens are held right now.</summary>
    public int ActiveCount => _requests.Values.Count(static token => token is not null);

    public bool Contains(SensorId sensor) => _requests.ContainsKey(sensor);

    /// <summary>Adds a sensor to or removes it from the wish list; requests or releases it at once while active.</summary>
    public void Set(SensorId sensor, bool wanted)
    {
        if (_disposed)
        {
            return;
        }

        if (wanted)
        {
            if (!_requests.ContainsKey(sensor))
            {
                _requests[sensor] = _active ? _session.RequestSensor(sensor) : null;
            }
        }
        else if (_requests.Remove(sensor, out var token))
        {
            token?.Dispose();
        }
    }

    /// <summary>Replaces the wish list (the on-demand sensors of the selected device).</summary>
    public void SetAll(IEnumerable<SensorId> sensors)
    {
        ArgumentNullException.ThrowIfNull(sensors);
        var wanted = sensors.ToHashSet();
        foreach (var sensor in _requests.Keys.Where(s => !wanted.Contains(s)).ToList())
        {
            Set(sensor, false);
        }

        foreach (var sensor in wanted)
        {
            Set(sensor, true);
        }
    }

    /// <summary>Requests the wish list while the page is visible and releases every token while it is hidden.</summary>
    public void SetActive(bool active)
    {
        if (_disposed || active == _active)
        {
            return;
        }

        _active = active;
        foreach (var sensor in _requests.Keys.ToList())
        {
            var token = _requests[sensor];
            if (active && token is null)
            {
                _requests[sensor] = _session.RequestSensor(sensor);
            }
            else if (!active && token is not null)
            {
                token.Dispose();
                _requests[sensor] = null;
            }
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        foreach (var token in _requests.Values)
        {
            token?.Dispose();
        }

        _requests.Clear();
    }
}
