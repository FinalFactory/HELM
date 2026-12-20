using Helm.Core.Platform;
using Helm.Core.Sensors;
using Helm.Runtime.Settings;

namespace Helm.Runtime;

/// <summary>
/// Turns the module choice in the settings into the sampler's provider list (Settings → Modules). Modules switched on
/// get fresh providers; modules switched off lose theirs at the next tick; modules that stay keep their provider
/// instances, so their rates and timing continue. Remembers which modules were loaded in this process, because a
/// module that loaded native code (<see cref="ModuleInfo.RequiresRestartToUnload"/>) keeps part of its cost until
/// HELM restarts.
/// </summary>
/// <remarks>Thread-safe. The sampler owns every provider handed to it and disposes removed ones.</remarks>
public sealed class ModuleManager
{
    private readonly Lock _lock = new();
    private readonly PlatformServices _services;
    private readonly SensorSampler _sampler;
    private readonly ModuleSlot[] _modules;
    private bool _initialized;

    public ModuleManager(PlatformServices services, SensorSampler sampler)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(sampler);
        _services = services;
        _sampler = sampler;
        _modules = [.. services.Modules.Select(static m => new ModuleSlot(m))];
    }

    /// <summary>All modules with their current state, in provider order.</summary>
    public IReadOnlyList<ModuleState> Modules
    {
        get
        {
            lock (_lock)
            {
                return [.. _modules.Select(static m => m.ToState())];
            }
        }
    }

    /// <summary>
    /// Records the user's choice in <paramref name="settings"/> (ids not mentioned keep their entry or default) and
    /// applies the result. Ids of modules this platform does not have are kept in the settings (the file may be
    /// shared with another machine) and reported in the messages.
    /// </summary>
    public ModuleApplyResult Apply(IReadOnlyDictionary<string, bool> enabled, ModuleSettings settings)
    {
        ArgumentNullException.ThrowIfNull(enabled);
        ArgumentNullException.ThrowIfNull(settings);
        var messages = new List<string>();
        foreach (var (id, on) in enabled)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(id, nameof(enabled));
            settings.Enabled[id] = on;
            if (!Array.Exists(_modules, m => m.Info.Id == id))
            {
                messages.Add($"Module '{id}' does not exist on this platform; the choice is kept in the settings.");
            }
        }

        var result = Apply(settings);
        return messages.Count == 0 ? result : result with { Messages = [.. messages, .. result.Messages] };
    }

    /// <summary>
    /// Brings the running providers in line with <paramref name="settings"/>: at start, and when the settings change
    /// (from the UI or a hand-edited file). Changes reach the sampler at its next tick.
    /// </summary>
    public ModuleApplyResult Apply(ModuleSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var messages = new List<string>();
        lock (_lock)
        {
            var changed = !_initialized;
            foreach (var module in _modules)
            {
                var want = settings.IsEnabled(module.Info.Id, module.Info.DefaultEnabled);
                if (want == module.Enabled)
                {
                    continue;
                }

                changed = true;
                module.Enabled = want;
                if (want)
                {
                    module.Load(_services.CreateModuleProviders(module.Info.Id));
                    if (_initialized)
                    {
                        messages.Add(module.Providers.Count > 0
                            ? $"{module.Info.Name}: switched on."
                            : $"{module.Info.Name}: switched on, but nothing it needs is available on this machine.");
                    }
                }
                else
                {
                    module.Unload();
                    if (_initialized)
                    {
                        messages.Add(module.RestartPending
                            ? $"{module.Info.Name}: switched off. Part of its memory is released only when HELM restarts."
                            : $"{module.Info.Name}: switched off.");
                    }
                }
            }

            if (changed)
            {
                // In provider order (vendor extensions first), so roles keep preferring vendor data.
                _sampler.SetProviders(_modules.SelectMany(static m => m.Providers));
            }

            _initialized = true;
            return new ModuleApplyResult(Array.Exists(_modules, static m => m.RestartPending), messages);
        }
    }

    private sealed class ModuleSlot(ModuleInfo info)
    {
        public ModuleInfo Info { get; } = info;
        public bool Enabled { get; set; }
        public IReadOnlyList<ISensorProvider> Providers { get; private set; } = [];
        public IReadOnlyList<string> ProviderNames { get; private set; } = [];

        /// <summary>Its providers ran at some point in this process.</summary>
        public bool EverLoaded { get; private set; }

        public bool RestartPending => !Enabled && EverLoaded && Info.RequiresRestartToUnload;

        public void Load(IReadOnlyList<ISensorProvider> providers)
        {
            Providers = providers;
            // Read once here: Name is the provider's own property and must not be called off the sampling thread later.
            ProviderNames = [.. providers.Select(static p => p.Name)];
            EverLoaded |= providers.Count > 0;
        }

        public void Unload()
        {
            Providers = [];
            ProviderNames = [];
        }

        public ModuleState ToState() =>
            new(Info, Enabled, Enabled && Providers.Count > 0, RestartPending, ProviderNames);
    }
}
