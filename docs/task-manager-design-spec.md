# HELM — Design Specification

Status: draft 2, 2026-10-10. Includes background collector, settings, and stall diagnosis.

## 1. Goal

A cross-platform system monitor for Windows, Linux and macOS built for hardware depth, native speed, and non-linear time graphs, paired with a calm, high-density visual hierarchy.

## 2. Technology

| Area | Choice | Reason |
|---|---|---|
| Language | C# on .NET 10 | One codebase, known language |
| UI | Avalonia | Windows, Linux (X11/Wayland), macOS from one UI |
| Build | Native AOT | Single binary, fast start, no runtime install |
| Rendering | Custom controls on Skia | Full control over graphs, no chart library |
| OS access | `LibraryImport` P/Invoke | Source-generated, AOT-safe |
| Elevated work | Separate helper process | UI never runs as root/admin |

Constraints from Native AOT: compiled bindings only, no reflection-based serializers, macOS builds need a Mac or a macOS CI runner.

## 3. Architecture

```
App (Avalonia UI)
  └── Core (sampling engine, history store, models)
        ├── Platform.Linux    (/proc, /sys, netlink, cgroups)
        ├── Platform.Windows  (NtQuerySystemInformation, PDH, ETW)
        └── Platform.MacOS    (libproc, sysctl, IOKit)
Helper (optional, elevated)  ←→  App via Unix socket / named pipe
```

- **Core** owns one sampling thread. The UI only reads snapshots; it never calls the OS.
- **Backends** implement small interfaces (`ICpuSource`, `IMemorySource`, `IProcessSource`, `INetworkSource`, `IDiskSource`, `IGpuSource`, `ISensorSource`).
- **A source reports "not available" instead of inventing a value.** The UI shows a dash, never a zero.
- Build order: Linux first, then Windows, then macOS.

## 4. Visual direction

Target feeling: modern, sci-fi, professional. Think mission-control console, not arcade cabinet.

### Visual design choices

| Avoided | Chosen for HELM |
|---|---|
| Segmented LED fonts for headings and values | One sans for labels, one mono with tabular digits for values |
| Saturated neon with glow on every line | Flat 1.5 px lines, soft area fill, no bloom |
| Rainbow level meters as the largest element | Compact numeric tiles with a small sparkline |
| Full-row red/green highlights in the process list | Neutral rows, a thin inline bar per value, status as a small dot |
| Several metrics with different units in one graph | One unit per graph, shared time axis and shared cursor |
| One long flat navigation list | Grouped navigation: Monitor, System, Analyze |

### Rules

1. **Colour carries meaning, never decoration.** Each metric has one fixed colour everywhere in the app. Warning and critical colours are reserved for states.
2. **One accent.** Selection, focus and the "now" marker use the same accent.
3. **Numbers are the interface.** Values use mono tabular digits so they do not jump while updating.
4. **Hairlines instead of boxes.** Panels are separated by 1 px lines and spacing. The sci-fi feel comes from small corner ticks, uppercase micro-labels and grid precision.
5. **Quiet until something is wrong.** At idle the screen is mostly grey-blue. Colour intensity rises only with load or alerts.

### Tokens (dark theme)

| Token | Value | Use |
|---|---|---|
| `bg.base` | `#0B0E13` | Window background |
| `bg.panel` | `#11151C` | Panels |
| `bg.raised` | `#171C25` | Hover, selected row |
| `line` | `#222A36` | Hairlines, grid |
| `text.primary` | `#E6EBF2` | Values, titles |
| `text.secondary` | `#9AA6B8` | Labels |
| `text.muted` | `#7C8798` | Axis text, units |
| `accent` | `#4FD1E0` | Selection, focus, "now" |
| `metric.cpu` | `#4FD1E0` | CPU |
| `metric.memory` | `#A78BFA` | Memory |
| `metric.gpu` | `#F2B45A` | GPU |
| `metric.network` | `#5FD39A` | Network |
| `metric.disk` | `#6BA6FF` | Disk |
| `state.warn` | `#F2B45A` | Warning |
| `state.crit` | `#FF6B6B` | Critical |

Typography: a geometric or grotesque sans for UI text (Barlow) and a mono with tabular digits for values (JetBrains Mono). Sizes: 11 px micro-labels (uppercase, letter-spaced), 13 px body, 20–28 px headline values. Spacing grid: 4 px. Corner radius: 2 px.

A light theme is not planned for the first version, but all colours go through tokens so it can be added.

## 5. Non-linear time graphs

The feature to keep. The right edge is "now" at full resolution; older data is compressed toward the left, so one graph shows the last seconds in detail and the last day as context.

### Mapping

For an age `t` (seconds before now), total window `T` and knee `t0`:

```
x = 1 − ln(1 + t / t0) / ln(1 + T / t0)      // 1 = right edge (now), 0 = left edge
```

- `t0` sets how much of the width stays close to linear. Default `t0 = 30 s`, `T = 24 h`.
- Axis ticks at fixed ages: now, 1 min, 10 min, 1 h, 6 h, 24 h (10 s only when the graph is wide enough for the label).
- Faint vertical bands mark each decade so the compression is visible and honest.
- A toggle switches any graph between logarithmic and linear time.

### Storage

Tiered ring buffers per metric; each tier keeps min, average and max per bucket:

| Tier | Resolution | Span | Buckets |
|---|---|---|---|
| 0 | 1 s | 10 min | 600 |
| 1 | 10 s | 2 h | 720 |
| 2 | 2 min | 24 h | 720 |

About 2,000 buckets per metric. Drawing picks the tier whose resolution matches the pixel density at that age and draws the min–max range as a soft band behind the average line, so short spikes stay visible after compression.

### Interaction

- One shared cursor across all graphs on a page; hovering shows the exact time and values.
- Clicking a point in time pins the process list to "top processes at that moment" (needs per-process history, see section 8).
- Drag to select a range, then zoom into it with linear time.

## 6. Layout of the main screen (see mockup)

1. **Title bar:** product name, host, uptime, search / command palette, "That was slow just now", sampling state.
2. **Navigation rail (left):** Monitor (Overview, Processes, Performance, Network, Storage), System (Services, Startup, Users, Hardware), Analyze (History, Incidents, Network activity, Power).
3. **Main graph:** CPU utilization on the logarithmic time axis; the header carries the headline values (utilization, clock, package temperature and power), with a per-core heat strip below it.
4. **Graph cards:** a 2×2 grid — Memory, Network, GPU, Disk — each a large time graph on the shared axis and cursor, with the headline value and sub-line in its header. (Changed 2026-10-11: the earlier vitals strip duplicated these graphs and was removed.)
5. **Process panel (right):** sortable, filterable, with inline bars for CPU and memory, grouped by application.
6. **Status bar:** data source health, process count, sample interval, alerts, collector state.

## 7. Views

| View | Content |
|---|---|
| Overview | Section 6 |
| Processes | Full tree, columns selectable, kill / priority / affinity, details drawer |
| Performance | One page per device: CPU (per core), memory, each GPU, each disk, each NIC |
| Network | Connections per process, listening ports, throughput |
| Storage | Volumes, SMART, usage breakdown |
| Services / Startup / Users | Platform-specific lists behind one common table control |
| Hardware | Static system information, sensors |
| History | Long-range non-linear graphs, pin a moment, compare two moments |
| Incidents | Recorded stalls with evidence and limitations (section 12) |
| Network activity | Apps using the network now and over time, all sockets, connection log, firewall rules, blocked connections, block/unblock an app |
| Power | Package power, frequency, battery where present |

## 8. Feature backlog (proposals, not decided)

- Per-process history, so a past spike can be traced to a process
- Alerts with rules (for example "process over 90 % CPU for 60 s")
- Process grouping by application, container or cgroup / job object
- Command palette for search and actions
- Remote hosts through the same helper protocol
- Export of a time range as a file

Confirmed so far: background collection (section 10), everything configurable (section 11), stall diagnosis (section 12).

## 9. Performance budget

| Item | Target |
|---|---|
| Idle CPU of the app at 1 s sampling | under 1 % of one core |
| Memory | under 150 MB |
| Cold start to first frame | under 300 ms |
| Frame cost of a full redraw | under 4 ms |

Redraw only when a new sample arrives or the pointer moves; no continuous animation loop.

Measured 2026-10-11 (Windows 11, Ryzen 9 9950X3D, Native AOT, defaults):

| Item | Target | Measured | |
|---|---|---|---|
| App idle CPU, in-process (UI + collection) | < 1 % | 2.0–2.6 % (Overview), 0.2 % minimized | over: ~1 % is UI rendering, the rest is sampling and Windows' ~25 ms per full process read |
| App memory | < 150 MB | ~70 MB private | ok |
| Cold start to first frame | < 300 ms | 125–150 ms | ok |
| Full redraw | < 4 ms | 4.1–4.9 ms on graph-heavy pages (software renderer, busy machine) | borderline |
| Collector background CPU | < 0.1 % | 0.12–0.19 % (the budget governor slows sampling when over) | over |
| Collector memory | < 30 MB | 18.5 MiB without NVML, 33 MiB with NVML | over with NVML (user decision: acceptable, module can be switched off) |
| History disk writes | < 50 MB/day | ~39 MiB/day (Linux) | ok |

## 10. Background collector

History only exists if something collects while the UI is closed, so the app is split in two processes:

| Process | Role | Lifetime |
|---|---|---|
| **Collector** | Samples, stores history, evaluates alerts. No UI libraries. | User's choice, see modes |
| **UI** | Reads live data and history from the collector, draws. | Only while the window is open |

The collector replaces the "Helper" from section 3: it is the one process that may run elevated, and the UI never does.

### Run modes (user setting)

| Mode | Behaviour |
|---|---|
| Always on | Collector runs as a system service (systemd unit, Windows service, launchd daemon) from boot. Opening the UI shows the full history. |
| With session | Collector starts at login, stops at logout. |
| With UI only | Collector starts and stops with the window. No history between sessions, zero cost when closed. |

### Staying cheap

- **Two sampling rates.** Fast (default 1 s) while a UI is connected, slow (default 10 s) in the background.
- **Top-N per-process history.** In the background only the processes above a threshold are stored, not all of them.
- **Expensive sources are on demand.** Tracing (section 12), SMART, sensors that wake devices: off unless a view or a rule needs them.
- **Compact storage.** The tiers from section 5 are written to disk in one fixed-size memory-mapped ring file (implemented 2026-10-10: ~40 KiB per sensor, 32 MiB default); old data is overwritten, the file never grows.
- **Self-accounting.** The collector measures its own CPU, memory and disk writes and shows them in the UI. If it exceeds the user's budget it lowers its own sampling rate and says so.

Targets for the collector in background mode: under 0.1 % of one core on average, under 30 MB memory, under 50 MB disk per day of history at default settings. These are goals to measure against, not measurements.

## 11. Settings

Principle: every default in this document is a setting. Nothing is hard-coded that a user could reasonably want to change.

- **Storage:** one human-readable config file (TOML), edited by the UI or by hand; the collector reloads it on change.
- **Collection:** run mode, both sampling rates, which sources are enabled, per-process history on/off and threshold, retention per tier, disk cap, resource budget for the collector.
- **Diagnosis:** tracing off / on demand / always-on ring buffer, hang threshold, which processes to watch.
- **Display:** time-axis knee and span, log or linear default, units, colours per metric, accent, density, columns, which tiles and graphs appear on Overview.
- **Alerts:** rules, thresholds, durations, notification channel.
- **Profiles:** named sets of settings (for example "Laptop on battery", "Diagnose") with one-click switching.
- **Scope:** system-wide settings live with the collector and need elevation to change; display settings are per user.

Every setting shows its cost where it has one (for example "always-on tracing: about 1–3 % CPU").

## 12. Stall diagnosis ("everything looks normal but it feels slow")

Utilization graphs answer "what is busy". A one-second pause when opening a folder is usually nothing being busy: a thread is **waiting** — on a shell extension, a network path that does not answer, a filter driver, a disk waking up, or a driver holding the CPU in an interrupt routine. This needs a second kind of data.

### Signals

| Signal | What it shows | Windows | Linux | macOS | Cost |
|---|---|---|---|---|---|
| Driver DPC/ISR time | Time each driver spends in interrupt and deferred routines | ETW kernel events (DPC, ISR) + image load to map address to driver | eBPF on irq/softirq tracepoints | not available without kernel tooling | low |
| UI hang detection | A window stopped answering for longer than a threshold | message-pump probe / hung-window check | compositor ping where exposed | limited | very low |
| Wait analysis | What the hung thread waited on and what woke it | ETW context switch + ready thread with stacks | eBPF off-CPU | `sample`/`spindump` | medium, ring buffer |
| File and filter latency | Slow file opens, and which filter driver (for example antivirus) delayed them | ETW file I/O + minifilter delay events | eBPF on VFS | limited | medium |
| Pressure | Share of time tasks were stalled on CPU, memory or I/O | derived from the above | PSI (`/proc/pressure`), nearly free | — | very low |

### How it stays cheap

- **Ring buffer, not a log.** Tracing writes into a fixed in-memory buffer that is continuously overwritten. Nothing is analysed or stored until a trigger fires.
- **Triggers:** a UI hang above the threshold (default 500 ms), DPC/ISR time above a limit, a file open slower than a limit, or the user pressing "that was slow just now".
- **On trigger** the last ~30 s of the buffer are analysed and saved as an **incident**.

### How it is shown

- Incidents appear as markers on every time graph and in a list under Analyze.
- An incident reads as a sentence with evidence, for example: "Explorer did not respond for 1.2 s. Its UI thread waited 1.1 s on a file open of `\\nas\share`, delayed in driver `xyz.sys`." Below it: the wait chain, the modules involved, and the raw numbers.
- A permanent "Drivers" page ranks drivers by DPC/ISR time, with history on the non-linear axis.
- The tool states what it could not see (for example "tracing was off" or "symbols unavailable") instead of guessing a cause.

### Limits

- Needs the elevated collector on every platform.
- DPC/ISR time covers interrupt work only. Total time spent inside a driver's code on behalf of a process needs sampled profiling with stack walks, which is on demand only.
- Tracing library choice on Windows must be checked against Native AOT; if it is not compatible, the collector's tracing module ships as a regular .NET component.
