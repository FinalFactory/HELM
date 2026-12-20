using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using Helm.App.Formatting;
using Helm.App.ViewModels.Performance;
using Helm.Core.Sensors;
using Helm.Runtime;

namespace Helm.App.ViewModels.Pages;

/// <summary>
/// The Hardware page: static system information, every component with its properties, the full sensor tree of all
/// components (value, session minimum and maximum, provider, role, cost; on-demand sensors can be switched on), and
/// the health of every provider. This is where every platform-specific sensor is visible.
/// </summary>
/// <remarks>
/// Minimum and maximum are tracked from every sample since the page was created, also while it is hidden (a few
/// comparisons per sensor); texts are only rebuilt while the page is visible. On-demand requests are held only while
/// the page is visible.
/// </remarks>
public sealed partial class HardwarePageViewModel : PageViewModel
{
    /// <summary>Kinds that count as devices even without properties.</summary>
    private static readonly HashSet<ComponentKind> DeviceKinds =
    [
        ComponentKind.Cpu, ComponentKind.Memory, ComponentKind.Gpu, ComponentKind.Disk, ComponentKind.NetworkInterface,
        ComponentKind.Battery, ComponentKind.Mainboard, ComponentKind.Cooler, ComponentKind.PowerSupply,
    ];

    private readonly IHelmSession _session;
    private readonly UiCoalescer _samples;
    private readonly UiCoalescer _settings;
    private readonly SensorRequests _requests;
    private readonly PageFormatter _formatter;
    private readonly Dictionary<string, ProviderRowViewModel> _providersByName = new(StringComparer.Ordinal);
    private List<SensorRowViewModel> _rows = [];
    private List<ComponentNodeViewModel> _roots = [];
    private SensorCatalog? _catalog;
    private bool _active;

    /// <param name="session">Data source.</param>
    /// <param name="post">Marshals work to the UI thread; null uses the dispatcher.</param>
    public HardwarePageViewModel(IHelmSession session, Action<Action>? post = null)
        : base("hardware", "Hardware")
    {
        ArgumentNullException.ThrowIfNull(session);
        _session = session;
        _formatter = new PageFormatter(ValueFormatter.From(session.Settings.Display));
        _requests = new SensorRequests(session);
        var host = session.Host;
        SystemFacts =
        [
            new FactViewModel("Host", host?.HostName ?? SensorFormatter.NotAvailable),
            new FactViewModel("OS", host?.OsName ?? SensorFormatter.NotAvailable),
            new FactViewModel("Version", host?.OsVersion ?? SensorFormatter.NotAvailable),
            new FactViewModel("Platform", session.PlatformName),
            new FactViewModel("Booted", host?.BootTime is { } boot
                ? ValueFormatter.FormatDateTime(boot)
                : SensorFormatter.NotAvailable),
            new FactViewModel("Collector", ValueFormatter.FormatCollector(session.Collector)),
        ];
        Diagnostics = session.Diagnostics;
        _samples = new UiCoalescer(Update, post);
        _settings = new UiCoalescer(ApplySettings, post);
        session.SampleArrived += _samples.Request;
        session.SettingsChanged += _settings.Request;
        Update();
    }

    /// <summary>Upper-case micro label.</summary>
    public string Label => Title.ToUpperInvariant();

    /// <summary>Host facts that do not change while HELM runs.</summary>
    public IReadOnlyList<FactViewModel> SystemFacts { get; }

    /// <summary>Platform and module messages from the session: what is missing and why.</summary>
    public IReadOnlyList<string> Diagnostics { get; }

    public bool HasDiagnostics => Diagnostics.Count > 0;

    /// <summary>Every sensor row, in catalog order (independent of the filter).</summary>
    public IReadOnlyList<SensorRowViewModel> AllSensors => _rows;

    /// <summary>The visible part of the tree, flattened: component nodes and sensor rows.</summary>
    public ObservableCollection<object> Rows { get; } = [];

    public ObservableCollection<ProviderRowViewModel> Providers { get; } = [];

    /// <summary>The page's on-demand wishes (sensors switched on by the user).</summary>
    public SensorRequests Requests => _requests;

    /// <summary>How many times values were refreshed; tests use it to prove idling.</summary>
    public int UpdateCount { get; private set; }

    [ObservableProperty]
    public partial string Uptime { get; private set; } = SensorFormatter.NotAvailable;

    [ObservableProperty]
    public partial IReadOnlyList<HardwareDeviceViewModel> Devices { get; private set; } = [];

    /// <summary>"174 sensors · 31 components", or the match count while filtering.</summary>
    [ObservableProperty]
    public partial string CountText { get; private set; } = "";

    /// <summary>Filters the tree by sensor or component name or id (case-insensitive).</summary>
    [ObservableProperty]
    public partial string SearchText { get; set; } = "";

    [ObservableProperty]
    public partial bool HasNoMatches { get; private set; }

    public override void SetActive(bool active)
    {
        _active = active;
        _requests.SetActive(active);
        if (active)
        {
            Update();
        }
    }

    partial void OnSearchTextChanged(string value) => Flatten();

    private void ApplySettings()
    {
        _formatter.Current = ValueFormatter.From(_session.Settings.Display);
        _catalog = null;
        Update();
    }

    private void Update()
    {
        var snapshot = _session.Latest;
        if (!ReferenceEquals(snapshot.Catalog, _catalog))
        {
            Rebuild(snapshot);
        }

        // Ranges are tracked from every sample; the cost while hidden is one comparison per sensor.
        foreach (var row in _rows)
        {
            row.Track(snapshot[row.Sensor]);
        }

        if (!_active && UpdateCount > 0)
        {
            return;
        }

        UpdateCount++;
        foreach (var row in _rows)
        {
            row.Refresh(snapshot[row.Sensor], _formatter, range: true);
        }

        Uptime = snapshot.Sequence > 0
            ? ValueFormatter.FormatUptime(_session.Host?.BootTime, snapshot.Time)
            : SensorFormatter.NotAvailable;
        UpdateProviders();
    }

    private void Rebuild(SensorSnapshot snapshot)
    {
        var catalog = snapshot.Catalog;
        _catalog = catalog;
        var previous = _rows.ToDictionary(static r => r.Sensor.Id);
        var nodes = new Dictionary<ComponentId, ComponentNodeViewModel>();
        var rows = new List<SensorRowViewModel>(catalog.Sensors.Count);

        // Roots: components without a parent, or whose parent is not in the catalog.
        var roots = new List<ComponentNodeViewModel>();
        foreach (var component in catalog.Components)
        {
            if (component.Parent is not { } parent || !catalog.TryGetComponent(parent, out _))
            {
                roots.Add(CreateNode(component, 0, catalog, nodes, rows, previous));
            }
        }

        _roots = roots;
        _rows = rows;
        Devices = CreateDevices(catalog, snapshot);
        CountText = Count(rows.Count, "sensor") + " · " + Count(catalog.Components.Count, "component");
        OnPropertyChanged(nameof(AllSensors));
        Flatten();
    }

    private ComponentNodeViewModel CreateNode(HardwareComponent component, int depth, SensorCatalog catalog,
        Dictionary<ComponentId, ComponentNodeViewModel> nodes, List<SensorRowViewModel> rows,
        Dictionary<SensorId, SensorRowViewModel> previous)
    {
        var node = new ComponentNodeViewModel(component, depth, OnNodeToggled);
        nodes[component.Id] = node;
        foreach (var sensor in catalog.GetSensors(component.Id))
        {
            var row = new SensorRowViewModel(sensor, component.Name, _requests, depth + 1);
            if (previous.TryGetValue(sensor.Id, out var old))
            {
                row.TakeRange(old);
            }

            node.Sensors.Add(row);
            rows.Add(row);
        }

        // The depth bound only guards against a malformed parent cycle.
        if (depth < 16)
        {
            foreach (var child in catalog.GetChildren(component.Id))
            {
                if (!nodes.ContainsKey(child.Id))
                {
                    node.Children.Add(CreateNode(child, depth + 1, catalog, nodes, rows, previous));
                }
            }
        }

        return node;
    }

    private List<HardwareDeviceViewModel> CreateDevices(SensorCatalog catalog, SensorSnapshot snapshot)
    {
        var devices = new List<HardwareDeviceViewModel>();
        foreach (var component in catalog.Components)
        {
            if (component.Properties.Count == 0 && !DeviceKinds.Contains(component.Kind))
            {
                continue;
            }

            var facts = new List<FactViewModel>(ComponentFacts.Describe(component, _formatter.Current));
            if (component.Kind == ComponentKind.Memory &&
                !component.Properties.ContainsKey(ComponentProperties.CapacityBytes) &&
                catalog.FindFirst(component.Id, SensorRole.MemoryTotal) is { } total)
            {
                facts.Insert(0, new FactViewModel("Installed", _formatter.Format(snapshot[total], total).ToString()));
            }

            devices.Add(new HardwareDeviceViewModel(ComponentNodeViewModel.KindLabel(component.Kind), component.Name,
                component.Id.Value, facts));
        }

        return devices;
    }

    private void UpdateProviders()
    {
        var statuses = _session.GetProviderStatuses();
        var changed = statuses.Count != Providers.Count;
        for (var i = 0; !changed && i < statuses.Count; i++)
        {
            changed = Providers[i].Name != statuses[i].Name;
        }

        if (changed)
        {
            Providers.Clear();
            foreach (var status in statuses)
            {
                if (!_providersByName.TryGetValue(status.Name, out var row))
                {
                    row = new ProviderRowViewModel(status.Name);
                    _providersByName[status.Name] = row;
                }

                Providers.Add(row);
            }
        }

        for (var i = 0; i < statuses.Count; i++)
        {
            Providers[i].Update(statuses[i]);
        }
    }

    /// <summary>Rebuilds the visible rows from the tree and the filter.</summary>
    private void Flatten()
    {
        Rows.Clear();
        var filter = SearchText.Trim();
        foreach (var root in _roots)
        {
            Append(root, filter, ancestorMatches: false);
        }

        HasNoMatches = filter.Length > 0 && Rows.Count == 0;
        if (filter.Length > 0)
        {
            var sensors = Rows.Count(static r => r is SensorRowViewModel);
            CountText = Count(sensors, "matching sensor");
        }
        else if (_catalog is not null)
        {
            CountText = Count(_rows.Count, "sensor") + " · " + Count(_catalog.Components.Count, "component");
        }
    }

    /// <summary>Appends a node and, if expanded (or while filtering), what matches below it. Returns whether anything did.</summary>
    private bool Append(ComponentNodeViewModel node, string filter, bool ancestorMatches)
    {
        if (filter.Length == 0)
        {
            Rows.Add(node);
            if (node.IsExpanded)
            {
                AppendChildren(node);
            }

            return true;
        }

        // While filtering: a matching component shows all its sensors; otherwise only matching sensors, and the
        // components on the way down to them.
        var matches = ancestorMatches || Matches(node.Name, node.Id, filter);
        var index = Rows.Count;
        Rows.Add(node);
        var any = matches;
        foreach (var sensor in node.Sensors)
        {
            if (matches || Matches(sensor.Name, sensor.Id, filter))
            {
                Rows.Add(sensor);
                any = true;
            }
        }

        foreach (var child in node.Children)
        {
            any |= Append(child, filter, matches);
        }

        if (!any)
        {
            Rows.RemoveAt(index);
        }

        return any;
    }

    private void AppendChildren(ComponentNodeViewModel node)
    {
        var position = Rows.Count;
        InsertChildren(node, ref position);
    }

    private void InsertChildren(ComponentNodeViewModel node, ref int position)
    {
        foreach (var sensor in node.Sensors)
        {
            Rows.Insert(position++, sensor);
        }

        foreach (var child in node.Children)
        {
            Rows.Insert(position++, child);
            if (child.IsExpanded)
            {
                InsertChildren(child, ref position);
            }
        }
    }

    /// <summary>Expanding or collapsing changes only the node's own range, so the list keeps its scroll position.</summary>
    private void OnNodeToggled(ComponentNodeViewModel node)
    {
        if (SearchText.Trim().Length > 0)
        {
            return;
        }

        var index = Rows.IndexOf(node);
        if (index < 0)
        {
            return;
        }

        // Remove everything below the node that belongs to it (deeper rows), then re-add when expanded.
        while (index + 1 < Rows.Count && DepthOf(Rows[index + 1]) > node.Depth)
        {
            Rows.RemoveAt(index + 1);
        }

        if (node.IsExpanded)
        {
            var position = index + 1;
            InsertChildren(node, ref position);
        }
    }

    private static int DepthOf(object row) => row switch
    {
        ComponentNodeViewModel node => node.Depth,
        SensorRowViewModel sensor => sensor.Depth,
        _ => 0,
    };

    private static bool Matches(string name, string id, string filter) =>
        name.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
        id.Contains(filter, StringComparison.OrdinalIgnoreCase);

    private static string Count(int count, string noun) =>
        ValueFormatter.FormatCount(count) + " " + noun + (count == 1 ? "" : "s");

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _session.SampleArrived -= _samples.Request;
            _session.SettingsChanged -= _settings.Request;
            _requests.Dispose();
        }

        base.Dispose(disposing);
    }
}
