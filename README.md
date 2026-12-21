<div align="center">

<img src="./src/Helm.App/Assets/helm.png" alt="HELM" width="112">

# HELM

**A fast, honest, cross-platform system monitor with 24-hour non-linear history graphs and stall diagnosis.**

Built in C# / .NET 10 with Native AOT and Avalonia UI for Windows, Linux, and macOS:<br>
zero runtime install, low background overhead, and an optional background collector service.

[![CI](https://img.shields.io/github/actions/workflow/status/FinalFactory/HELM/ci.yml?branch=main&style=flat-square&label=CI)](https://github.com/FinalFactory/HELM/actions/workflows/ci.yml)
[![Release](https://img.shields.io/github/v/release/FinalFactory/HELM?style=flat-square&color=4FD1E0)](https://github.com/FinalFactory/HELM/releases/latest)
[![License: MIT](https://img.shields.io/badge/License-MIT-64748B?style=flat-square)](LICENSE)
[![Ko-fi](https://img.shields.io/badge/Support-Ko--fi-FF5E5B?style=flat-square&logo=ko-fi&logoColor=white)](https://ko-fi.com/finalfactory)

[Features](#features) · [Download](#download--run) · [Background collector](#background-collector) · [Auto-updates](#auto-updates) · [Troubleshooting](#troubleshooting) · [Build from source](#build-from-source) · [Architecture](#architecture)

<br>

<img src="./docs/screenshots/overview.png" alt="HELM Overview: synchronized logarithmic vitals graphs for CPU, memory, GPU, network and disk" width="100%">

<sub>Overview · synchronized 24-hour logarithmic graphs (recent seconds detailed on the right, full day visible on the left).<br>All screenshots come from the built-in demo with synthetic data (`helm --demo`).</sub>

</div>

## Features

- **Honest data, no elevation required**: unavailable metrics stay `NaN` and render as a dash (`—`), never invented or defaulted to zero. Everything that needs administrator/root rights degrades cleanly with a diagnostic explaining why.
- **One time axis across 24 hours**: logarithmic graphs keep the last seconds sharp on the right while showing the full day on the left, with a one-click toggle to linear time.
- **Overview & Performance**: CPU (total, breakdown, per-core load/clock/power, temperature, PSI), memory, GPUs (vendor-neutral + NVIDIA NVML), disks (throughput, queue/busy, SMART/NVMe temperatures), and network interfaces.
- **Processes**: flat, grouped-by-app, and tree views with Task-Manager-level columns (CPU, private/working-set memory + trend, cumulative I/O and page faults, GPU, network, start time, parent, session user, hosted services), priority control, and process termination.
- **Network activity & firewall**: per-application live traffic and 24-hour graphs, open sockets with background reverse-DNS lookup, connection log, and one-click firewall block/unblock (Windows Firewall, `nft`/`ufw`/`firewalld`, macOS `pf`).
- **System views**: Services (list + start/stop), Startup items, User sessions, and the full Hardware sensor catalog.
- **History & stall diagnosis**: persistent fixed-size memory-mapped multi-tier history with sensor pinning and comparison; automatic incident capture for hung windows (Windows), PSI pressure spikes (Linux), alert triggers, and manual **"That was slow just now"** markers with top processes and evidence.
- **Built-in collector management & updates**: install, update, start, stop, or remove the background collector right from *Settings → Collection* (HELM connects in-place without restarting), and opt in to SHA-256-verified GitHub Release updates in *Settings → About*.
- **Native AOT**: self-contained native executables (`helm` and `helm-collector`) with fast startup and no Electron or runtime install.

<table>
  <tr>
    <td width="50%"><img src="./docs/screenshots/performance.png" alt="HELM Performance view showing CPU per-core activity and breakdown"></td>
    <td width="50%"><img src="./docs/screenshots/network-activity.png" alt="HELM Network Activity view showing per-app traffic, open connections and firewall controls"></td>
  </tr>
  <tr>
    <td><sub><b>Performance.</b> Per-core CPU load, clocks, power, memory, GPU, disk, and network on synchronized graphs.</sub></td>
    <td><sub><b>Network activity &amp; firewall.</b> Per-app 24h traffic, live endpoints, and one-click app blocking. On Windows, per-app byte rates require running as administrator or with the system service.</sub></td>
  </tr>
  <tr>
    <td><img src="./docs/screenshots/processes.png" alt="HELM Processes view with grouped apps, memory trends, and details pane"></td>
    <td><img src="./docs/screenshots/incidents.png" alt="HELM Incidents view showing captured stall events and evidence"></td>
  </tr>
  <tr>
    <td><sub><b>Processes.</b> Flat, grouped, and tree views with live sparklines, memory trends, and hosted services.</sub></td>
    <td><sub><b>Stall diagnosis.</b> Automatic hang/PSI/alert capture plus manual "That was slow just now" snapshots.</sub></td>
  </tr>
</table>

## Download & Run

Prebuilt Native AOT binaries are published on [GitHub Releases](https://github.com/FinalFactory/HELM/releases):

| Platform | Artifact | How to run |
| --- | --- | --- |
| **Windows (x64)** | `helm-win-x64.zip` | Extract and run `helm.exe` (keep `helm-collector.exe`, the `.dll` files, and `THIRD-PARTY-NOTICES.md` together). |
| **Linux (x64, AppImage)** | `HELM-x86_64.AppImage` | `chmod +x HELM-x86_64.AppImage && ./HELM-x86_64.AppImage` (also supports `./HELM-x86_64.AppImage helm-collector …`). |
| **Linux (x64, tarball)** | `helm-linux-x64.tar.gz` | Extract and run `./helm`. |
| **macOS (Apple Silicon)** | `helm-osx-arm64.tar.gz` | Extract and run `./helm` *(CI-built; untested on physical macOS hardware)*. |

> [!NOTE]
> Release binaries are not currently code-signed, so Windows SmartScreen or macOS Gatekeeper may ask for confirmation on first launch.

### Command-line options

```bash
helm --demo                 # synthetic data, no host sampling
helm --page processes       # open directly on a page (overview, processes, performance,
                            # network, storage, services, startup, users, hardware,
                            # history, incidents, power, activity, settings)
helm --collector            # spawn helm-collector as a child process
helm --in-process           # ignore any running collector and sample in-process
```

## Background collector

HELM ships as two binaries that work together:

- **`helm`** — the Avalonia desktop UI. By default (`with_ui`), it samples in-process while the window is open.
- **`helm-collector`** — an optional background daemon/service that keeps 24-hour sensor history, per-process history, network activity, alerts, and stall incidents recording while the window is closed, and serves open `helm` windows over a local Unix domain socket.

Open **Settings → Collection**, choose **From login** (no admin/root) or **Always on** (system service, keeps elevated metrics like Windows per-app network traffic without UAC prompts when opening the UI), and click **Install**. HELM connects to the collector in-place without restarting, detects when the installed service binary is older than the bundled one, and offers one-click **Update**, **Start/Stop**, and **Uninstall**.

Command-line install scripts are also provided in [`packaging/`](packaging/):

| OS | From login (no admin/root) | Always on (system service) |
| --- | --- | --- |
| **Windows** | `packaging\windows\install-session-autostart.ps1` | `packaging\windows\install-service.ps1` *(elevated PowerShell)* |
| **Linux** | `packaging/linux/install.sh session` | `sudo packaging/linux/install.sh system` |
| **macOS** | `packaging/macos/install.sh session` | `sudo packaging/macos/install.sh system` |

See [`docs/collector.md`](docs/collector.md) for run modes, paths, socket permissions, and IPC details.

## Auto-updates

HELM never phones home by default. In **Settings → About**, you can:

- click **Check for updates** on demand, or
- opt in to **Check for updates on startup** (and optionally include pre-releases).

When a newer version is available on [GitHub Releases](https://github.com/FinalFactory/HELM/releases), HELM downloads the platform artifact (`helm-win-x64.zip`, `HELM-x86_64.AppImage`, `helm-linux-x64.tar.gz`, or `helm-osx-arm64.tar.gz`), verifies its SHA-256 against `SHA256SUMS.txt`, replaces the installation atomically, and relaunches — automatically updating any installed background collector service or login autostart right after restart (and surfacing an `update service` indicator in the status bar and *Settings → About* if a collector is ever behind).

## Troubleshooting

<details>
<summary><strong>Windows Network Activity shows dashes (—) for per-app receive/send rates</strong></summary>

- Per-app network byte counters on Windows require ETW kernel session access (administrator rights). Non-elevated HELM still lists open connections and remote endpoints.
- Install the **Always on** system service in *Settings → Collection* once — the service runs as `LocalSystem`, so you get full per-app network graphs and 24h history without UAC prompts every time you open HELM.

</details>

<details>
<summary><strong>Windows SmartScreen or macOS Gatekeeper warns on first launch</strong></summary>

- Release binaries are currently unsigned. On Windows, click **More info → Run anyway** (or verify against `SHA256SUMS.txt`). On macOS, right-click → **Open** or remove quarantine with `xattr -dr com.apple.quarantine ./helm ./helm-collector`.

</details>

<details>
<summary><strong>Collision with Kubernetes <code>helm</code> on PATH</strong></summary>

- If you already use Kubernetes `helm`, keep HELM outside `PATH` and launch it via its full path, shortcut, or AppImage (`./HELM-x86_64.AppImage`).

</details>

<details>
<summary><strong>Platform verification status</strong></summary>

- **Windows & Linux:** actively built, tested, and verified on real systems (including Docker + Linux AppImage smoke tests).
- **macOS:** compiles and builds in CI (`macos-15`), **untested on physical macOS hardware**.

</details>

## Build from source

Requires the **.NET 10 SDK** (`10.0.100+`). Native AOT publishing requires the target OS's native toolchain (Visual Studio C++ build tools on Windows, `clang` + `zlib1g-dev` on Linux, Xcode Command Line Tools on macOS).

```bash
dotnet build HELM.slnx -c Release
dotnet test HELM.slnx -c Release
dotnet run --project src/Helm.App -- --demo
```

### Publish Native AOT binaries

```powershell
# Windows (x64)
pwsh packaging/publish.ps1
```

```bash
# Linux (x64) + AppImage
bash packaging/publish.sh linux-x64
bash packaging/linux/build-appimage.sh

# macOS (Apple Silicon)
bash packaging/publish.sh osx-arm64
```

Output lands in `packaging/out/<runtime>` (and `packaging/out/HELM-x86_64.AppImage`).

## Architecture

| Path | Responsibility |
| --- | --- |
| `src/Helm.Core` | Sensor model, sampler/engine, tiered history store, process tracker, platform contracts. No OS calls. |
| `src/Helm.Platform.Windows` / `.Linux` / `.MacOS` | OS backends (`IPlatformBackend`) using AOT-safe `[LibraryImport]` P/Invoke and `/proc`/`/sys`. |
| `src/Helm.Sensors.Nvml` | Optional NVIDIA NVML provider (Windows + Linux). |
| `src/Helm.Platform` | Composition root (`HelmPlatform.CreateServices()`). |
| `src/Helm.Runtime` | TOML settings, module switching, alert rules, incident recorder, `LocalSession`. |
| `src/Helm.Ipc`, `src/Helm.Collector` | Binary Unix-socket protocol, `RemoteSession`, service management, and `helm-collector`. |
| `src/Helm.App` | Avalonia UI (`helm`), custom Skia graphs, GitHub updater, depends only on `IHelmSession`. |
| `tools/Helm.SensorDump` | CLI tool to inspect all live sensors and per-provider sampling costs. |
| `tests/*` | xUnit unit, fixture, IPC fuzz/backpressure, and headless Avalonia UI tests. |

Further docs: [`docs/task-manager-design-spec.md`](docs/task-manager-design-spec.md) · [`docs/sensors.md`](docs/sensors.md) · [`docs/collector.md`](docs/collector.md).

## License

HELM is licensed under the **[MIT License](LICENSE)**.

Third-party libraries, bundled fonts (SIL Open Font License 1.1), NVIDIA `nvml.h` interface declarations, and the optional Linux AppImage wrapper retain their own licenses and notices — see [`THIRD-PARTY-NOTICES.md`](THIRD-PARTY-NOTICES.md).

---

<div align="center">

[Releases](https://github.com/FinalFactory/HELM/releases) · [Report an issue](https://github.com/FinalFactory/HELM/issues) · [Third-party notices](THIRD-PARTY-NOTICES.md) · [MIT License](LICENSE) · [Support on Ko-fi](https://ko-fi.com/finalfactory)

</div>
