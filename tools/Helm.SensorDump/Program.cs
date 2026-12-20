using System.Diagnostics;
using System.Text;
using Helm.Core.Platform;
using Helm.Core.Sensors;
using Helm.Platform;

// Prints every sensor the current platform offers, samples it live through the real engine, and reports what
// the sampling itself cost. Usage: helm-sensordump [--samples N] [--interval MS] [--all] [--filter TEXT]
// --all shows unavailable sensors and also samples the on-demand (High-cost) ones.
var samples = 3;
var interval = TimeSpan.FromSeconds(1);
var showUnavailable = false;
string? filter = null;
for (var i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--samples" when i + 1 < args.Length:
            samples = Math.Max(2, int.Parse(args[++i], CultureInfo.InvariantCulture));
            break;
        case "--interval" when i + 1 < args.Length:
            interval = TimeSpan.FromMilliseconds(int.Parse(args[++i], CultureInfo.InvariantCulture));
            break;
        case "--all":
            showUnavailable = true;
            break;
        case "--filter" when i + 1 < args.Length:
            filter = args[++i];
            break;
        default:
            Console.Error.WriteLine("Usage: helm-sensordump [--samples N] [--interval MS] [--all] [--filter TEXT]");
            return 2;
    }
}

Console.OutputEncoding = Encoding.UTF8;
var startCpu = Process.GetCurrentProcess().TotalProcessorTime;

using var services = HelmPlatform.CreateServices();
var providers = services.CreateSensorProviders();
var store = new SensorSnapshotStore();
using var engine = new SensorEngine(new SensorSampler(providers), interval);
engine.Sampler.AddSink(store);

using var done = new ManualResetEventSlim();
var received = 0;
store.Updated += () =>
{
    if (Interlocked.Increment(ref received) >= samples)
    {
        done.Set();
    }
};

// --all also keeps on-demand (High-cost) sensors sampled, so they can be checked too.
var requests = new List<IDisposable>();
if (showUnavailable)
{
    engine.Sampler.Initialize();
    requests.AddRange(engine.Sampler.Catalog.Sensors.Where(s => s.Cost == SensorCost.High)
        .Select(s => engine.Sampler.Request(s.Id)));
}

var wall = Stopwatch.StartNew();
engine.Start();
done.Wait(TimeSpan.FromSeconds(30) + interval * samples);
engine.Stop();
wall.Stop();
requests.ForEach(static r => r.Dispose());

var snapshot = store.Capture();
var catalog = snapshot.Catalog;

if (services.TryGet<IHostInfo>(out var host))
{
    Console.WriteLine($"{host.HostName} · {host.OsName} {host.OsVersion} · booted {host.BootTime?.ToString("u", CultureInfo.InvariantCulture) ?? "—"}");
}

Console.WriteLine($"Platform: {services.PlatformName} · {catalog.Sensors.Count} sensors on {catalog.Components.Count} components · catalog v{catalog.Version} · {snapshot.Sequence} ticks");
Console.WriteLine();

PrintComponent(ComponentIds.System, 0, []);
foreach (var orphan in catalog.Components.Where(c => c.Parent is null && c.Id != ComponentIds.System))
{
    PrintComponent(orphan.Id, 0, []);
}

Console.WriteLine();
Console.WriteLine("Providers:");
foreach (var status in engine.Sampler.GetProviderStatuses())
{
    Console.WriteLine($"  {status.Name,-20} {status.State,-8} {status.SensorCount,4} sensors  avg {status.AverageSampleDuration.TotalMilliseconds,7:F3} ms  last {status.LastSampleDuration.TotalMilliseconds,7:F3} ms{(status.LastError is null ? "" : "  error: " + status.LastError)}");
    foreach (var diagnostic in status.Diagnostics)
    {
        Console.WriteLine($"    note: {diagnostic}");
    }
}

foreach (var diagnostic in services.Diagnostics)
{
    Console.WriteLine($"  note: {diagnostic}");
}

var stats = engine.Sampler.GetStatistics();
var process = Process.GetCurrentProcess();
var cpu = process.TotalProcessorTime - startCpu;
Console.WriteLine();
Console.WriteLine($"Sampler: {stats.TickCount} ticks, avg {stats.AverageTickDuration.TotalMilliseconds:F3} ms, last {stats.LastTickDuration.TotalMilliseconds:F3} ms{(stats.LastSinkError is null ? "" : ", sink error: " + stats.LastSinkError)}");
Console.WriteLine($"Process: CPU {cpu.TotalMilliseconds:F0} ms over {wall.Elapsed.TotalSeconds:F1} s, working set {process.WorkingSet64 / 1048576.0:F1} MiB, private {process.PrivateMemorySize64 / 1048576.0:F1} MiB, GC heap {GC.GetTotalMemory(false) / 1048576.0:F1} MiB");
if (engine.LastError is not null)
{
    Console.WriteLine($"Engine error: {engine.LastError}");
}

return 0;

void PrintComponent(ComponentId id, int depth, HashSet<ComponentId> visited)
{
    if (!visited.Add(id) || !catalog.TryGetComponent(id, out var component))
    {
        return;
    }

    var indent = new string(' ', depth * 2);
    var properties = component.Properties.Count == 0
        ? ""
        : "  {" + string.Join(", ", component.Properties.Select(p => $"{p.Key}={p.Value}")) + "}";
    Console.WriteLine($"{indent}[{component.Kind}] {component.Name}  ({component.Id}){properties}");

    foreach (var sensor in catalog.GetSensors(id))
    {
        var value = snapshot[sensor];
        if (!showUnavailable && !value.IsAvailable)
        {
            continue;
        }

        if (filter is not null && !sensor.Id.Value.Contains(filter, StringComparison.OrdinalIgnoreCase) &&
            !sensor.Name.Contains(filter, StringComparison.OrdinalIgnoreCase))
        {
            continue;
        }

        var role = sensor.Role == SensorRole.None ? "" : $"  <{sensor.Role}>";
        var cost = sensor.Cost == SensorCost.Low ? "" : $"  cost={sensor.Cost}";
        Console.WriteLine($"{indent}  {sensor.Name,-28} {SensorFormatter.Format(value, sensor),14}   {sensor.Id}{role}{cost}");
    }

    foreach (var child in catalog.GetChildren(id))
    {
        PrintComponent(child.Id, depth + 1, visited);
    }
}
