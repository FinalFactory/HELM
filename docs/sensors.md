# Sensor system

How HELM gets numbers out of the OS. Read this before adding a sensor, a provider or a platform.

## Layers

```
UI / history / alerts                         read SampleFrame / SensorSnapshot, look up by SensorRole or SensorId
   │
SensorEngine (thread) ─► SensorSampler        one sampling thread, one contiguous value buffer, sinks per tick
   │
ISensorProvider  (the only plugin contract)
   ├── standard providers in Core             CpuSensorProvider, MemorySensorProvider, DiskSensorProvider, NetworkSensorProvider
   │      └── domain sources (platform)       ICpuSource, ICpuFrequencySource, IMemorySource, IDiskSource, INetworkSource
   ├── platform providers                     hwmon, PSI, thermal zones, PDH GPU, battery, SMC, …
   └── vendor providers (cross-platform)      NVML, …
```

- **`ISensorProvider`** is the one contract the engine drives. `Discover` declares components and sensors;
  `Sample` writes values through a `SensorWriter`. All calls happen on the sampling thread.
- **Domain sources** exist for the metrics every platform has (CPU, memory, disk, network). The platform only
  reads raw counters; the core does the math (deltas, rates, utilization, totals). This keeps sensor ids and
  semantics identical on every OS, and a new platform only has to write small readers.
- **Platform providers** cover everything heterogeneous or platform-only (temperatures, fans, PSI, DPC time).
  They implement `ISensorProvider` directly.
- **Features** are any other platform capability, registered by interface on `PlatformBuilder.AddFeature<T>` and
  looked up with `PlatformServices.TryGet<T>`. A missing feature is normal: callers must handle "not supported".

## Backends

A backend is an `IPlatformBackend` whose `Configure(PlatformBuilder)` registers what works on this machine:

| Call | For |
|---|---|
| `AddFeature<ICpuSource>(…)` etc. | domain sources and other features |
| `AddSensorProvider(() => …)` | extra providers; the factory returns null if unsupported |
| `AddDiagnostic("…")` | why something is missing ("NVML not installed") |

Vendor libraries that work on several OSes (NVML) are backend *extensions*: another `IPlatformBackend`
passed to `PlatformBuilder.Build(backend, extensions)`. `Helm.Platform.HelmPlatform` is the composition root.

**Adding a platform:** create `Helm.Platform.<Os>`, implement `IPlatformBackend`, register whichever sources you
have, add it to `HelmPlatform`. Everything you do not register shows as "not available"; nothing else changes.

**Adding a platform-only capability:** implement `ISensorProvider` (if it produces numbers) or define a feature
interface (if it does something else) and register it from that platform's backend only. The core and other
platforms need no change; the UI shows any sensor generically through its descriptor.

## Identity

| Type | Example | Rule |
|---|---|---|
| `ComponentId` | `cpu`, `cpu/0`, `gpu/pci-0000:01:00.0`, `storage/nvme0n1`, `net/eth0` | Use `ComponentIds` helpers. Same physical part = same id, so providers merge onto one component. |
| `SensorId` | `cpu/0/core/3/utilization`, `gpu/pci-0000:01:00.0/temperature` | `{component}/{key}`. Stable across restarts; history and settings key on it. |
| `SensorRole` | `CpuTotalUtilization`, `GpuTemperature` | Well-known meaning for platform-independent code. `None` for platform-specific sensors. |
| `SensorKind` | `Temperature` | Fixes the unit. Values are always canonical: % 0–100, °C, Hz, W, V, A, RPM, bytes, bytes/s, J, s, count, 1/s. |

Shared component ids: `cpu` (all processors: totals, breakdown, average clock), `cpu/{package}` (per-core
sensors as `core/{n}/…`, package temperature and power), `memory`, `storage` + `storage/{disk}`, `net` + `net/{if}`,
`gpu/pci-{address}` (fallback `gpu/{key}`), `battery/{key}`, anything else `{category}/{key}`. Every top-level
component's parent is `system`; the sampler adds a placeholder for any parent nobody declares.

**Merging.** Several providers may declare one component. The first *full* declaration fixes kind, name and parent;
properties are merged (first value per key wins). A provider that only attaches sensors to a component another
provider describes better (hwmon temperature on `cpu/0`, PSI on `memory`, NVMe temperature on `storage/nvme0n1`)
declares it with `IsReference = true`, so its placeholder name never wins over the real one, whatever the provider
order. Two providers on one component must use distinct sensor keys: the Windows D3D GPU provider prefixes its keys
with `d3d/`, NVML uses plain keys; a duplicate sensor id faults the later provider.

**One role per component.** The sampler keeps each `SensorRole` once per component: the first provider in order
keeps it, later duplicates become `SensorRole.None`. `FindAll(role)` therefore never counts one device twice.

**Collisions.** `ComponentIds.Sanitize` is not injective (`Eth 0` and `eth_0` both become `eth_0`). Providers that
derive ids from OS names claim them through `ComponentIdSet`, which appends `-2`, `-3`, … instead of faulting.

**Properties.** Static facts use the keys and formats in `ComponentProperties` (`pci-address`, `pci-vendor-id`,
`capacity-bytes`, …); read them with `HardwareComponent.TryGetUInt64` / `TryGetPciAddress`.

**Parsing shared formats.** PCI addresses go through `PciAddress.TryParse` (sysfs, NVML and VMD forms; 32-bit domain).

## Values

- One `double` per sensor in a contiguous buffer; **NaN means not available**. Every slot of a provider is reset to
  NaN before its `Sample`, so a value that is not written is shown as a dash, never stale and never invented.
- `SensorWriter.Set` stores NaN and infinities as "not available".
- Rates come from `CounterRate` (handles first sample, resets and zero elapsed time). Counters narrower than 64
  bits go through `WrappingCounter`. Never hand-roll delta math.
- Display text comes from `SensorFormatter` only.

## Sampling

- `SensorSampler.SampleOnce` runs each due provider and publishes one `SampleFrame` to every `ISampleSink`.
  A tick allocates nothing; a new catalog is built only when some provider's declarations really changed.
- **`TopologyChanged`** (device added or removed): nothing from that call counts and the provider must not have moved
  its delta state. The sampler rediscovers it and samples it again *in the same tick*, keeping its timing, so the
  frame is never blank and devices that stayed keep their rates. Providers carry per-device state across `Discover`
  keyed by a stable device key (see `DiskSensorProvider`). A second change in the same tick waits for the next tick.
- `ISensorProvider.MinimumInterval` throttles slow providers; their values stay in the frame between samples.
- `SensorCost.High` sensors are sampled only while requested (`SensorSampler.Request(id)`). A provider whose
  sensors are all inactive is not called at all.
- `SampleContext.IsFirstSample` is true after discovery, failure or idle: delta-based providers only prime then.
- Exceptions and `SampleStatus.Failed` mark a provider `Failing`; after `MaxConsecutiveFailures` it is `Faulted`
  and rediscovered after `FaultRetryDelay`, doubling per fault up to `MaxFaultRetryDelay`. A retry that yields the
  same declarations does not create a new catalog. One broken provider never stops the others.
- `ISensorRegistrar.AddDiagnostic` explains what a provider could not offer; it appears in `ProviderStatus.Diagnostics`.
- Hotplug-capable providers are registered even when nothing is present: a provider with zero sensors is still
  sampled at its `MinimumInterval`, rescans cheaply, and returns `TopologyChanged` when hardware appears.
- `SensorEngine`: `SampleNow` never ticks sooner than `MinimumOnDemandSpacing` (250 ms) after the previous tick;
  interval changes re-plan the wait without an extra tick; `Start`/`Stop`/`Dispose` are safe from any thread,
  including a sink on the sampling thread.
- Every provider's sample time is measured (`GetProviderStatuses`), so the collector can account for its own cost.
- Provider order: backend extensions (vendor libraries) first, then the backend's own providers, then the standard
  providers. `SensorCatalog.FindFirst(role)` therefore prefers vendor data (NVML over D3D counters).

## What exists today

| Platform | Domain sources | Platform-specific providers |
|---|---|---|
| Windows | CPU times (processor groups), clocks (PDH, NUMA-aware instance mapping), memory + page files, disks (`IOCTL_DISK_PERFORMANCE`; hot-pluggable drives opened per read), network (`GetIfEntry2`, link speed per read, change notifications), host info, processes (`SystemProcessInformation`) + process control | GPU utilization/memory per engine (PDH + D3DKMT, `d3d/…`, ids by PCI or PnP instance path), GPU temperature/fan/clocks for every vendor (D3DKMT `ADAPTERPERFDATA`, `windows.gpu.sensors`), CPU package and per-physical-core power (Energy Meter Interface, `windows.emi`, no driver), system activity (`system/windows/…`), ACPI thermal zones, battery/UPS (always registered, hotplug) |
| Linux | `/proc/stat` (present CPUs), cpufreq, `/proc/meminfo`, `/proc/diskstats` (disks keyed by WWID / model+serial), `/proc/net/dev` (+ link speed), host info, processes (`/proc/<pid>/stat`, `statm`, `io`; kept-open files) + process control | hwmon (temperatures, fans, voltages, power; storage chips in `linux.hwmon.storage` every 10 s), PSI pressure, amdgpu DRM, power_supply battery; hwmon/DRM/battery rescan for hotplug |
| macOS (compiles, never run) | `host_processor_info`, `host_statistics64`, IOKit block storage, `net.link.generic.ifalldata` (64-bit counters; `NET_RT_IFLIST2` fallback), host info, processes (`proc_pidinfo`, `proc_pid_rusage`) + process control | battery (AppleSmartBattery), thermal pressure (`system/macos/thermal-pressure`) |
| NVIDIA (Windows, Linux) | — | NVML: utilization, memory (v2 used + reserved), temperature, power, energy (on demand), clocks, fan target duty (`GpuFanControl`), encoder/decoder; suspended GPUs skipped on Linux |

Missing hardware sensors and the ranked plan for them: `docs/research/hardware-sensors.md`.

## Beyond sensors: other platform features

Registered with `PlatformBuilder.AddFeature<T>` and optional per platform (the UI explains what is missing):

| Feature | Windows | Linux | macOS (never run) |
|---|---|---|---|
| `IProcessSource`, `IProcessControl` | `SystemProcessInformation`; terminate/priority | `/proc/<pid>/*` (kept-open files); `kill`, `setpriority` | `proc_pidinfo`, `proc_pid_rusage`; `kill`, `setpriority` |
| `IServiceList`, `IServiceControl` | SCM (`EnumServicesStatusExW` ~0.6 ms per ~330 services; per-service config ~130 ms first time, cached by registry last-write time, ~5 ms after) | `systemctl` on demand (no shell, `--no-ask-password`); not registered without systemd | `launchctl list` + XML plists; no control |
| `IStartupItems` | Run/RunOnce keys + StartupApproved, Startup folders | XDG autostart + enabled systemd user units | LaunchAgents (no Login Items API) |
| `IUserSessions` | WTS sessions | utmp (x64 384 B, arm64 400 B records) | utmpx |
| `IHangDetector` | top-level windows + `IsHungAppWindow` (~0.2 µs per window, no messages sent); not in session 0 | — (PSI pressure incidents instead) | — |
| `IProcessMetricSource` (GPU) | PDH `GPU Engine` / `GPU Process Memory` per pid (~1 ms) | DRM fdinfo (`drm-engine-*`, `drm-memory-*`) | — |
| `IProcessMetricSource` (network) | ETW Microsoft-Windows-Kernel-Network, **elevated only** | sock_diag TCP byte counters (TCP only; other users' sockets need root) | — (no public API) |
| `INetworkConnectionSource` | `GetExtendedTcpTable`/`UdpTable` (~1.3 ms for ~860 sockets) | netlink sock_diag (~0.35 ms per dump) + `/proc/<pid>/fd` inode map | libproc socket fdinfo (own processes) |
| `IFirewall` | Defender Firewall: rules from the registry, block/remove via `netsh` (UAC prompt when not elevated), blocked connections via WFP when elevated | nftables/ufw/firewalld read-only (root); no per-program blocking in Linux firewalls | Application Firewall via `socketfilterfw` (admin prompt) |

Incidents (spec section 12) are built in Core (`IncidentRecorder`): a preallocated ring of the last 30 s of frames
(0 bytes per tick), triggers from "that was slow just now", hung windows, PSI pressure and alerts, evidence from the
sensors that deviated most plus the top processes, and stated limitations.

## Provider checklist

- Allocate nothing in `Sample`: open handles and buffers in the constructor or `Discover`, parse bytes in place
  (`SysFile`, `Ascii`, `TokenReader` on Linux).
- `Discover` must be repeatable: each call starts from scratch and invalidates old handles.
- Declare only sensors the machine really has. Unknown → don't declare; temporarily unreadable → don't write.
- Expensive or device-waking reads: `SensorCost.High` and check `writer.IsActive(handle)`.
- P/Invoke with `[LibraryImport]` only (source-generated, AOT-safe); dynamic vendor libraries via
  `NativeLibrary.TryLoad` + function pointers. No reflection, no `dynamic`, no WMI/COM interop that needs runtime marshalling.
- Never require elevation to start. Elevated-only data goes in providers that report a diagnostic when denied.
- Measure before sampling something every tick. Known expensive calls: PDH `\System` and `\Process` objects
  (~18 ms per collection), `GetPerformanceInfo` (walks every process, 0.3-0.5 ms), `D3DKMTQueryStatistics` and
  `NODEPERFDATA` per GPU node (~0.4–1 ms each), EMI per-core reads (up to ~1.6 ms wall each: on demand only), NVML
  fan (~0.6 ms) and energy (~1.5 ms), reading every process (~25 ms CPU on Windows with ~750 processes, ~10 µs per
  process on Linux). Use `MinimumInterval` or `SensorCost.High`.

## Measured cost (2026-10-10, Ryzen 9 9950X3D, RTX 4090, Native AOT, 1 s ticks)

| | Windows | Linux (Docker, JIT) |
|---|---|---|
| Sensors | 170 | 96 |
| Average tick | 2.8–4.6 ms (GPU PDH ~1.4 ms, CPU incl. PDH clocks ~0.8–1 ms, NVML slow ~0.6 ms) | ~0.6 ms steady |
| Private memory | 27.4 MiB, of which NVML init ~14 MiB | — |
| GC heap | 0.6 MiB, 0 bytes allocated per tick (tested) | 0 bytes per tick (tested) |
