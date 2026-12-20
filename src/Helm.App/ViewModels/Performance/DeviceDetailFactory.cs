using System.Globalization;
using Avalonia.Media;
using Helm.Core.Sensors;

namespace Helm.App.ViewModels.Performance;

/// <summary>
/// Builds the Performance page's device list and device details from the sensor catalog. Devices are found by
/// component (<see cref="ComponentIds.Cpu"/>, <see cref="ComponentIds.Memory"/>, every <see cref="ComponentKind.Gpu"/>,
/// <see cref="ComponentKind.Disk"/> and <see cref="ComponentKind.NetworkInterface"/>), sections by role and kind. Each
/// section claims the sensors it shows; the rest of the device lands in "More sensors", so a sensor that only one
/// platform or vendor offers is still listed with its live value.
/// </summary>
public static class DeviceDetailFactory
{
    public static IReadOnlyList<DeviceItemViewModel> CreateDevices(SensorCatalog catalog, MetricPalette palette,
        GraphContext context)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(palette);
        ArgumentNullException.ThrowIfNull(context);
        var devices = new List<DeviceItemViewModel>();
        Add(devices, DeviceKind.Cpu, "CPU", new DeviceScope(catalog, ComponentIds.Cpu),
            palette.ForComponent(ComponentKind.Cpu), context);
        Add(devices, DeviceKind.Memory, "Memory", new DeviceScope(catalog, ComponentIds.Memory),
            palette.ForComponent(ComponentKind.Memory), context);
        AddAll(devices, catalog, ComponentKind.Gpu, DeviceKind.Gpu, "GPU", palette.ForComponent(ComponentKind.Gpu),
            context);
        AddAll(devices, catalog, ComponentKind.Disk, DeviceKind.Disk, "Disk", palette.ForComponent(ComponentKind.Disk),
            context);
        AddAll(devices, catalog, ComponentKind.NetworkInterface, DeviceKind.Network, "Network",
            palette.ForComponent(ComponentKind.NetworkInterface), context);
        return devices;
    }

    /// <summary>The GPU's headline load: the role holder, else its first utilization sensor (D3D-only adapters).</summary>
    public static SensorDescriptor? GpuMain(DeviceScope scope)
    {
        ArgumentNullException.ThrowIfNull(scope);
        return scope.Find(SensorRole.GpuUtilization) ??
            scope.Sensors.FirstOrDefault(static s => s.Kind == SensorKind.Utilization);
    }

    public static DeviceDetailViewModel CreateDetail(DeviceItemViewModel device, SensorCatalog catalog,
        PageFormatter formatter)
    {
        ArgumentNullException.ThrowIfNull(device);
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(formatter);
        var builder = new Builder(device, catalog, formatter);
        switch (device.Kind)
        {
            case DeviceKind.Cpu:
                builder.BuildCpu();
                break;
            case DeviceKind.Memory:
                builder.BuildMemory();
                break;
            case DeviceKind.Gpu:
                builder.BuildGpu();
                break;
            case DeviceKind.Disk:
                builder.BuildDisk();
                break;
            case DeviceKind.Network:
                builder.BuildNetwork();
                break;
        }

        return builder.Create();
    }

    private static void Add(List<DeviceItemViewModel> devices, DeviceKind kind, string label, DeviceScope scope,
        Color color, GraphContext context)
    {
        // A device without any sensor (a placeholder component) has nothing to show.
        if (scope.Sensors.Count > 0)
        {
            devices.Add(new DeviceItemViewModel(kind, label, scope, color, context));
        }
    }

    private static void AddAll(List<DeviceItemViewModel> devices, SensorCatalog catalog, ComponentKind componentKind,
        DeviceKind kind, string label, Color color, GraphContext context)
    {
        var index = 0;
        foreach (var component in catalog.Components)
        {
            if (component.Kind != componentKind)
            {
                continue;
            }

            var scope = new DeviceScope(catalog, component.Id);
            if (scope.Sensors.Count > 0)
            {
                devices.Add(new DeviceItemViewModel(kind,
                    string.Create(CultureInfo.InvariantCulture, $"{label} {index}"), scope, color, context));
                index++;
            }
        }
    }

    private sealed class Builder(DeviceItemViewModel device, SensorCatalog catalog, PageFormatter formatter)
    {
        private readonly DeviceScope _scope = device.Scope;
        private readonly HashSet<SensorId> _claimed = [];
        private readonly List<GraphPanelViewModel> _graphs = [];
        private readonly List<FigureViewModel> _figures = [];
        private readonly List<BarGroupViewModel> _bars = [];
        private readonly List<CoreViewModel> _cores = [];
        private GraphPanelViewModel? _main;
        private string _description = "";

        public void BuildCpu()
        {
            Main("Utilization", _scope.Find(SensorRole.CpuTotalUtilization), 100);
            var component = _scope.Component;
            if (component is not null)
            {
                var parts = new List<string>();
                if (component.TryGetUInt64(ComponentProperties.PhysicalCores, out var cores))
                {
                    parts.Add(cores.ToString(CultureInfo.InvariantCulture) + " cores");
                }

                if (component.TryGetUInt64(ComponentProperties.LogicalProcessors, out var threads))
                {
                    parts.Add(threads.ToString(CultureInfo.InvariantCulture) + " threads");
                }

                _description = string.Join(" · ", parts);
            }

            // Per logical processor: the shared id convention {package}/core/{n}/utilization and …/clock.
            foreach (var load in new CpuCoreSensors().Find(catalog))
            {
                if (!_scope.Components.Contains(load.Component))
                {
                    continue;
                }

                var id = load.Id.Value;
                var clockId = new SensorId(id[..^"utilization".Length] + "clock");
                var clock = catalog.TryGetSensor(clockId, out var found) ? found : null;
                Claim(load);
                Claim(clock);
                _cores.Add(new CoreViewModel(load.Name, load, clock) { Fill = device.Brush });
            }

            Graph("Clock", _scope.Find(SensorRole.CpuAverageClock));
            Graph("Package temperature", _scope.Find(SensorRole.CpuPackageTemperature));
            Graph("Package power", _scope.Find(SensorRole.CpuPackagePower));
            PressureGraphs();

            // The time breakdown: utilization sensors of the CPU as a whole without a role (user, system, irq, …).
            Bars("Breakdown", catalog.GetSensors(ComponentIds.Cpu)
                .Where(s => s.Kind == SensorKind.Utilization && s.Role == SensorRole.None));
        }

        public void BuildMemory()
        {
            var total = _scope.Find(SensorRole.MemoryTotal);
            Main("Used", _scope.Find(SensorRole.MemoryUsed), maximumSensor: total);
            Graph("Available", _scope.Find(SensorRole.MemoryAvailable), maximumSensor: total);
            Graph("Cached", _scope.FindKey("cached"), maximumSensor: total);
            var swapTotal = _scope.Find(SensorRole.SwapTotal);
            var swapUsed = _scope.Find(SensorRole.SwapUsed);
            Graph("Swap used", swapUsed, maximumSensor: swapTotal);
            var commitLimit = _scope.Find(SensorRole.CommitLimit);
            var committed = _scope.Find(SensorRole.CommitTotal);
            Graph("Committed", committed, maximumSensor: commitLimit);
            PressureGraphs();

            Figure("Installed", total);
            Figure("Load", _scope.Find(SensorRole.MemoryUtilization));
            Figure("Swap", swapUsed, swapTotal);
            Figure("Commit", committed, commitLimit);
        }

        public void BuildGpu()
        {
            Main("Utilization", GpuMain(_scope), 100);
            var component = _scope.Component;
            Describe(ComponentProperties.Description);

            var memoryTotal = _scope.Find(SensorRole.GpuMemoryTotal);
            var memoryUsed = _scope.Find(SensorRole.GpuMemoryUsed);
            var installed = component is not null &&
                component.TryGetUInt64(ComponentProperties.DedicatedMemoryBytes, out var dedicated)
                    ? dedicated
                    : double.NaN;
            Graph("Memory used", memoryUsed, installed, memoryTotal);
            Graph("Temperature", _scope.Find(SensorRole.GpuTemperature));
            Graph("Power", _scope.Find(SensorRole.GpuPower));
            Graph("Core clock", _scope.Find(SensorRole.GpuCoreClock));
            Graph("Fan", _scope.Find(SensorRole.GpuFanSpeed) ?? _scope.Find(SensorRole.GpuFanControl));

            Figure("Memory", memoryUsed, memoryTotal);

            // Every other engine load (NVML encoder/decoder, D3D engine classes) as bars.
            Bars("Engines", _scope.Sensors.Where(s => s.Kind == SensorKind.Utilization));

            // Further clocks and fans from any provider (memory clock, D3D clock, the other fan reading).
            foreach (var sensor in _scope.Sensors.Where(s => !_claimed.Contains(s.Id) &&
                         s.Kind is SensorKind.Clock or SensorKind.FanSpeed or SensorKind.FanControl).ToList())
            {
                Figure(sensor.Name, sensor);
            }
        }

        public void BuildDisk()
        {
            var active = _scope.Find(SensorRole.DiskActiveTime);
            if (active is not null)
            {
                Main("Active time", active, 100);
            }
            else
            {
                Main("Read", _scope.Find(SensorRole.DiskReadRate));
            }

            Describe(ComponentProperties.Model);
            Graph("Read", _scope.Find(SensorRole.DiskReadRate));
            Graph("Write", _scope.Find(SensorRole.DiskWriteRate));
            Graph("Temperature", _scope.Find(SensorRole.DiskTemperature));
        }

        public void BuildNetwork()
        {
            Main("Receive", _scope.Find(SensorRole.NetworkReceiveRate));
            Describe(ComponentProperties.Description);
            Graph("Send", _scope.Find(SensorRole.NetworkSendRate));
            Figure("Link speed", _scope.FindKey("link-speed"));
        }

        public DeviceDetailViewModel Create()
        {
            var main = _main ?? new GraphPanelViewModel("Utilization", null, device.Color, device.Context, formatter);
            var facts = _scope.Component is { } component
                ? ComponentFacts.Describe(component, formatter.Current)
                : [];
            var more = new List<SensorRowViewModel>();
            var onDemand = new List<SensorId>();
            foreach (var sensor in _scope.Sensors)
            {
                if (sensor.Cost == SensorCost.High)
                {
                    onDemand.Add(sensor.Id);
                }

                if (!_claimed.Contains(sensor.Id))
                {
                    // The component is named only when it is not the device itself (the CPU's "Package 0").
                    var componentName = sensor.Component == _scope.Root ? ""
                        : catalog.TryGetComponent(sensor.Component, out var owner) ? owner.Name
                        : sensor.Component.Value;
                    more.Add(new SensorRowViewModel(sensor, componentName));
                }
            }

            return new DeviceDetailViewModel(device, _description, main, _graphs, facts, _figures, _bars, _cores, more,
                onDemand, formatter);
        }

        /// <summary>A property as the description under the name, unless it only repeats the name.</summary>
        private void Describe(string property)
        {
            var text = _scope.Component?.GetProperty(property);
            if (!string.IsNullOrWhiteSpace(text) && !string.Equals(text, _scope.Component?.Name, StringComparison.Ordinal))
            {
                _description = text;
            }
        }

        private SensorDescriptor? Claim(SensorDescriptor? sensor)
        {
            if (sensor is not null)
            {
                _claimed.Add(sensor.Id);
            }

            return sensor;
        }

        private void Main(string title, SensorDescriptor? sensor, double maximum = double.NaN,
            SensorDescriptor? maximumSensor = null)
        {
            Claim(sensor);
            _main = new GraphPanelViewModel(title, sensor, device.Color, device.Context, formatter, maximum,
                maximumSensor);
        }

        private void Graph(string title, SensorDescriptor? sensor, double maximum = double.NaN,
            SensorDescriptor? maximumSensor = null)
        {
            if (sensor is null || _claimed.Contains(sensor.Id))
            {
                return;
            }

            Claim(sensor);
            _graphs.Add(new GraphPanelViewModel(title, sensor, device.Color, device.Context, formatter,
                sensor.Unit == SensorUnit.Percent && double.IsNaN(maximum) && sensor.Kind != SensorKind.Pressure
                    ? 100
                    : maximum,
                maximumSensor));
        }

        /// <summary>Pressure (Linux PSI) on any component of the device, one graph each.</summary>
        private void PressureGraphs()
        {
            foreach (var sensor in _scope.Sensors.Where(static s => s.Kind == SensorKind.Pressure).ToList())
            {
                Graph(sensor.Name, sensor);
            }
        }

        private void Figure(string label, SensorDescriptor? sensor, SensorDescriptor? whole = null)
        {
            if (sensor is null)
            {
                return;
            }

            // Figures may repeat a graphed value next to its whole ("Swap 1.2 / 16.0 GiB"); they still claim both.
            Claim(sensor);
            Claim(whole);
            _figures.Add(new FigureViewModel(label, sensor, formatter, whole));
        }

        private void Bars(string title, IEnumerable<SensorDescriptor> sensors)
        {
            var rows = new List<BarViewModel>();
            foreach (var sensor in sensors.ToList())
            {
                if (_claimed.Contains(sensor.Id))
                {
                    continue;
                }

                Claim(sensor);
                rows.Add(new BarViewModel(sensor.Name, sensor));
            }

            if (rows.Count > 0)
            {
                _bars.Add(new BarGroupViewModel(title, rows, device.Brush));
            }
        }
    }
}
