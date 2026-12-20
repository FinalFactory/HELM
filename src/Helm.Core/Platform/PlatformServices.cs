using System.Diagnostics.CodeAnalysis;
using Helm.Core.Sensors;
using Helm.Core.Sensors.Standard;

namespace Helm.Core.Platform;

/// <summary>
/// A platform backend (Windows, Linux, macOS, …). It does not implement a fixed fat interface; it registers
/// whatever it supports as features and modules, so a new platform can start with one source and grow, and a
/// platform-only capability needs no change to the others.
/// </summary>
public interface IPlatformBackend
{
    /// <summary>Short name: <c>windows</c>, <c>linux</c>, <c>macos</c>.</summary>
    string Name { get; }

    /// <summary>
    /// Registers features and modules. Must not throw for missing hardware or permissions: register only what
    /// works and record the rest with <see cref="PlatformBuilder.AddDiagnostic"/>.
    /// </summary>
    void Configure(PlatformBuilder builder);
}

/// <summary>Collects a backend's registrations. See <see cref="IPlatformBackend.Configure"/>.</summary>
public sealed class PlatformBuilder
{
    private readonly Dictionary<Type, object> _features = [];
    private readonly Dictionary<Type, List<object>> _multiFeatures = [];
    private readonly List<ModuleRegistration> _modules = [];
    private readonly List<string> _diagnostics = [];
    private int _anonymousModules;

    /// <summary>
    /// Registers a feature under the interface <typeparamref name="TFeature"/>. Features are looked up by that
    /// exact type with <see cref="PlatformServices.TryGet{TFeature}"/>. An object implementing several feature
    /// interfaces is registered once per interface. If it implements <see cref="IDisposable"/>, it is disposed
    /// once with the services.
    /// </summary>
    /// <exception cref="InvalidOperationException">A feature of this type is already registered.</exception>
    public PlatformBuilder AddFeature<TFeature>(TFeature feature)
        where TFeature : class
    {
        ArgumentNullException.ThrowIfNull(feature);
        if (!_features.TryAdd(typeof(TFeature), feature))
        {
            throw new InvalidOperationException($"Feature {typeof(TFeature).Name} is already registered.");
        }

        return this;
    }

    /// <summary>
    /// Registers one of several features of the same type, for feature types that may come from more than one place
    /// (per-process GPU use from the OS counters and per-process network traffic from another source are both an
    /// <see cref="Processes.IProcessMetricSource"/>). Read them with <see cref="PlatformServices.GetAll{TFeature}"/>, in
    /// registration order (backend extensions first). Disposed with the services like any feature.
    /// </summary>
    public PlatformBuilder AddMultiFeature<TFeature>(TFeature feature)
        where TFeature : class
    {
        ArgumentNullException.ThrowIfNull(feature);
        if (!_multiFeatures.TryGetValue(typeof(TFeature), out var list))
        {
            _multiFeatures[typeof(TFeature)] = list = [];
        }

        list.Add(feature);
        return this;
    }

    /// <summary>
    /// Registers a module: sensor providers the user can switch on or off as one unit. Each factory runs when the
    /// module is loaded; returning null means "not supported on this machine". A module id may be registered once.
    /// </summary>
    /// <exception cref="InvalidOperationException">A module with this id is already registered.</exception>
    public PlatformBuilder AddModule(ModuleInfo module, params Func<ISensorProvider?>[] factories)
    {
        ArgumentNullException.ThrowIfNull(module);
        ArgumentException.ThrowIfNullOrWhiteSpace(module.Id, nameof(module));
        ArgumentNullException.ThrowIfNull(factories);
        if (_modules.Exists(m => m.Info.Id == module.Id) || IsStandardId(module.Id))
        {
            throw new InvalidOperationException($"Module '{module.Id}' is already registered.");
        }

        foreach (var factory in factories)
        {
            ArgumentNullException.ThrowIfNull(factory, nameof(factories));
        }

        _modules.Add(new ModuleRegistration(module, [.. factories]));
        return this;
    }

    /// <summary>
    /// Registers one provider as its own anonymous, always-on module. Prefer <see cref="AddModule"/>, which gives
    /// the user a name and description to decide on.
    /// </summary>
    public PlatformBuilder AddSensorProvider(Func<ISensorProvider?> factory)
    {
        ArgumentNullException.ThrowIfNull(factory);
        var id = string.Create(CultureInfo.InvariantCulture, $"extra.{++_anonymousModules}");
        return AddModule(new ModuleInfo(id, "Additional sensors", "Sensors registered without a module."), factory);
    }

    /// <summary>Records why something is not available ("NVML not installed", "no permission for /dev/cpu/0/msr").</summary>
    public PlatformBuilder AddDiagnostic(string message)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(message);
        _diagnostics.Add(message);
        return this;
    }

    /// <summary>
    /// Runs the registrations and returns the result. <paramref name="extensions"/> (vendor libraries such as NVML)
    /// are configured before <paramref name="backend"/>, so their providers come first and
    /// <see cref="SensorCatalog.FindFirst(SensorRole)"/> prefers vendor data over generic OS counters.
    /// </summary>
    public static PlatformServices Build(IPlatformBackend backend, params IEnumerable<IPlatformBackend> extensions)
    {
        ArgumentNullException.ThrowIfNull(backend);
        ArgumentNullException.ThrowIfNull(extensions);
        var builder = new PlatformBuilder();
        foreach (var extension in extensions)
        {
            extension.Configure(builder);
        }

        backend.Configure(builder);
        return new PlatformServices(backend.Name, builder._features, builder._multiFeatures, builder._modules,
            builder._diagnostics);
    }

    internal static bool IsStandardId(string id) => id is ModuleInfo.StandardIds.Cpu or ModuleInfo.StandardIds.Memory
        or ModuleInfo.StandardIds.Disk or ModuleInfo.StandardIds.Network;
}

internal sealed record ModuleRegistration(ModuleInfo Info, Func<ISensorProvider?>[] Factories);

/// <summary>
/// What the current platform offers: features looked up by interface, and modules that create sensor providers.
/// Thread-safe.
/// </summary>
public sealed class PlatformServices : IDisposable
{
    private readonly Dictionary<Type, object> _features;
    private readonly Dictionary<Type, List<object>> _multiFeatures;
    private readonly List<ModuleRegistration> _modules;
    private readonly Lock _diagnosticsLock = new();
    private readonly List<string> _diagnostics;
    private bool _disposed;

    internal PlatformServices(string platformName, Dictionary<Type, object> features,
        Dictionary<Type, List<object>> multiFeatures, List<ModuleRegistration> modules, List<string> diagnostics)
    {
        PlatformName = platformName;
        _features = features;
        _multiFeatures = multiFeatures;
        _diagnostics = diagnostics;
        _modules = [.. modules, .. StandardModules()];
        Modules = _modules.Select(static m => m.Info).ToArray();
    }

    public string PlatformName { get; }

    /// <summary>
    /// All modules in provider order: extensions, then the backend's own, then the standard CPU, memory, disk and
    /// network modules (only those whose source this platform registered).
    /// </summary>
    public IReadOnlyList<ModuleInfo> Modules { get; }

    /// <summary>Messages about features and providers that are not available, and why.</summary>
    public IReadOnlyList<string> Diagnostics
    {
        get
        {
            lock (_diagnosticsLock)
            {
                return [.. _diagnostics];
            }
        }
    }

    public bool TryGet<TFeature>([NotNullWhen(true)] out TFeature? feature)
        where TFeature : class
    {
        if (_features.TryGetValue(typeof(TFeature), out var value))
        {
            feature = (TFeature)value;
            return true;
        }

        feature = null;
        return false;
    }

    public TFeature? Get<TFeature>()
        where TFeature : class => TryGet<TFeature>(out var feature) ? feature : null;

    public bool Has<TFeature>()
        where TFeature : class => _features.ContainsKey(typeof(TFeature));

    /// <summary>
    /// Every feature of this type: the one registered with <see cref="PlatformBuilder.AddFeature{TFeature}"/> (if
    /// any) first, then those registered with <see cref="PlatformBuilder.AddMultiFeature{TFeature}"/> in order.
    /// </summary>
    public IReadOnlyList<TFeature> GetAll<TFeature>()
        where TFeature : class
    {
        var all = new List<TFeature>();
        if (TryGet<TFeature>(out var single))
        {
            all.Add(single);
        }

        if (_multiFeatures.TryGetValue(typeof(TFeature), out var list))
        {
            foreach (var feature in list)
            {
                all.Add((TFeature)feature);
            }
        }

        return all;
    }

    /// <summary>
    /// Creates fresh providers for one module. A factory that returns null is skipped ("not on this machine"); one
    /// that throws is recorded as a diagnostic. The caller owns the providers; the sources stay owned by these
    /// services and must outlive them.
    /// </summary>
    /// <exception cref="ArgumentException">No module has this id.</exception>
    public IReadOnlyList<ISensorProvider> CreateModuleProviders(string moduleId)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var module = _modules.Find(m => m.Info.Id == moduleId) ??
            throw new ArgumentException($"Unknown module '{moduleId}'.", nameof(moduleId));

        var providers = new List<ISensorProvider>();
        foreach (var factory in module.Factories)
        {
            try
            {
                if (factory() is { } provider)
                {
                    providers.Add(provider);
                }
            }
#pragma warning disable CA1031 // A module that cannot start is reported, not fatal.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                AddDiagnostic($"{module.Info.Name}: could not start: {ex.GetType().Name}: {ex.Message}");
            }
        }

        return providers;
    }

    /// <summary>
    /// Creates the providers of every enabled module in provider order (see <see cref="Modules"/>), so
    /// <see cref="SensorCatalog.FindFirst(SensorRole)"/> prefers vendor data.
    /// </summary>
    /// <param name="isEnabled">Decides per module; null uses <see cref="ModuleInfo.DefaultEnabled"/>.</param>
    public IReadOnlyList<ISensorProvider> CreateSensorProviders(Func<ModuleInfo, bool>? isEnabled = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var providers = new List<ISensorProvider>();
        foreach (var module in Modules)
        {
            if (isEnabled?.Invoke(module) ?? module.DefaultEnabled)
            {
                providers.AddRange(CreateModuleProviders(module.Id));
            }
        }

        return providers;
    }

    private IEnumerable<ModuleRegistration> StandardModules()
    {
        if (TryGet<ICpuSource>(out var cpu))
        {
            yield return new ModuleRegistration(
                new ModuleInfo(ModuleInfo.StandardIds.Cpu, "CPU", "Processor utilization, time breakdown and clocks."),
                [() => new CpuSensorProvider(cpu, Get<ICpuFrequencySource>())]);
        }

        if (TryGet<IMemorySource>(out var memory))
        {
            yield return new ModuleRegistration(
                new ModuleInfo(ModuleInfo.StandardIds.Memory, "Memory", "Physical memory, swap and commit."),
                [() => new MemorySensorProvider(memory)]);
        }

        if (TryGet<IDiskSource>(out var disk))
        {
            yield return new ModuleRegistration(
                new ModuleInfo(ModuleInfo.StandardIds.Disk, "Disks", "Throughput, operations and active time per disk."),
                [() => new DiskSensorProvider(disk)]);
        }

        if (TryGet<INetworkSource>(out var network))
        {
            yield return new ModuleRegistration(
                new ModuleInfo(ModuleInfo.StandardIds.Network, "Network", "Throughput per interface and in total."),
                [() => new NetworkSensorProvider(network)]);
        }
    }

    private void AddDiagnostic(string message)
    {
        lock (_diagnosticsLock)
        {
            if (!_diagnostics.Contains(message))
            {
                _diagnostics.Add(message);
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
        // By reference: two distinct features may compare equal. One failing Dispose must not leak the others.
        var disposables = new HashSet<object>(ReferenceEqualityComparer.Instance);
        foreach (var feature in _features.Values.Concat(_multiFeatures.Values.SelectMany(static list => list)))
        {
            if (feature is not IDisposable disposable || !disposables.Add(feature))
            {
                continue;
            }

            try
            {
                disposable.Dispose();
            }
#pragma warning disable CA1031 // Keep releasing the remaining handles.
            catch (Exception)
#pragma warning restore CA1031
            {
            }
        }
    }
}
