<p align="center">
  <img src="src/Helm.App/Assets/helm.png" alt="HELM" width="160" />
</p>

<h1 align="center">HELM</h1>

<p align="center">
  <strong>A cross-platform system monitor with non-linear history graphs, stall diagnosis, and a low-overhead background collector — built in C# / .NET 10 with Native AOT and Avalonia UI.</strong>
</p>

<p align="center">
  <a href="https://github.com/FinalFactory/HELM/releases/latest"><img src="https://img.shields.io/github/v/release/FinalFactory/HELM?style=flat-square&color=4FD1E0" alt="GitHub Release" /></a>
  <a href="LICENSE"><img src="https://img.shields.io/github/license/FinalFactory/HELM?style=flat-square" alt="License" /></a>
  <img src="https://img.shields.io/badge/.NET-10.0-512BD4?style=flat-square&logo=dotnet" alt=".NET 10" />
  <img src="https://img.shields.io/badge/Native_AOT-Windows_%7C_Linux_%7C_macOS-222A36?style=flat-square" alt="Native AOT" />
</p>

---

## Screenshots

*Captured using `helm --demo`. On Windows, per-app network traffic rates and 24h graphs require running as administrator or with the `helm-collector` system service (non-elevated Windows still shows open connections and remote endpoints).*

### Overview
![HELM Overview](docs/screenshots/overview.png)

### Performance
![HELM Performance](docs/screenshots/performance.png)

### Network Activity & Firewall
![HELM Network Activity](docs/screenshots/network-activity.png)

### Processes & Stall Diagnosis
<table>
  <tr>
    <td><img src="docs/screenshots/processes.png" alt="HELM Processes" /></td>
    <td><img src="docs/screenshots/incidents.png" alt="HELM Incidents" /></td>
  </tr>
</table>

---

## What is HELM?

HELM is a native desktop system monitor for **Windows**, **Linux**, and **macOS** designed around four rules:

- **Honest data:** an unavailable metric is `NaN` and shown as a dash (`—`), never invented or defaulted to zero.
- **No elevation required to start:** everything that needs administrator/root rights degrades cleanly with a diagnostic explaining why.
- **Native AOT, no runtime install:** single self-contained executables (`helm` and `helm-collector`) with fast startup and no Electron overhead.
- **One time axis across 24 hours:** logarithmic time graphs show the last seconds in full detail on the right while keeping the last day visible on the left, with a one-click toggle to linear time.

HELM consists of two binaries that ship together:

- **`helm`** — the Avalonia desktop UI. Runs standalone in-process by default, or connects automatically to a running `helm-collector` over a local Unix domain socket.
- **`helm-collector`** — an optional background daemon/service that samples sensors, keeps a fixed-size memory-mapped multi-tier history ring, evaluates alert rules, records stall incidents, and serves any open `helm` windows.

## Features

- **Overview & Performance:** CPU (total, breakdown, per-core load/clock/power, temperature, PSI), memory, GPUs (vendor-neutral + NVIDIA NVML), disks (throughput, queue/busy, SMART/NVMe temperatures), and network interfaces — all on synchronized logarithmic or linear graphs.
- **Processes:** flat, grouped-by-app, and tree views with Task-Manager-level columns (CPU, memory + trend, cumulative I/O and page faults, GPU, network, running time, parent, session user, hosted services), priority control, and process termination.
- **Network activity & firewall:** per-application live traffic and 24h traffic history, open socket list with background reverse-DNS lookup, connection log, and one-click firewall block/unblock (Windows Firewall, `nft`/`ufw`/`firewalld`, macOS `pf`).
- **System views:** Services (list + start/stop), Startup items, User sessions, and Hardware sensor catalog.
- **History & Stall diagnosis:** 24h persistent multi-tier history with sensor pinning and comparison; automatic incident capture for hung windows (Windows), PSI pressure spikes (Linux), alert triggers, and manual **"That was slow just now"** markers with evidence and top processes.
- **Modules, Service & Updates:** TOML configuration, alert rules, user-selectable sensor modules, built-in **Settings → Collection** management for the background collector service/autostart (Install / Update / Start / Stop / Uninstall), and opt-in GitHub Releases auto-updates in **Settings → About** (Windows zip, Linux AppImage & tar.gz, macOS tar.gz, SHA-256 verified).
- **Demo mode:** run `helm --demo` on any machine to explore the UI with synthetic data without sampling the host.

## Download & Run

Prebuilt Native AOT binaries are published via GitHub Releases:

| Platform | Artifact | How to run |
|---|---|---|
| **Windows (x64)** | `helm-win-x64.zip` | Extract and run `helm.exe` (keep `helm-collector.exe`, the `.dll` files, and `THIRD-PARTY-NOTICES.md` together). |
| **Linux (x64, AppImage)** | `HELM-x86_64.AppImage` | `chmod +x HELM-x86_64.AppImage && ./HELM-x86_64.AppImage` (also supports `./HELM-x86_64.AppImage helm-collector …`). |
| **Linux (x64, tarball)** | `helm-linux-x64.tar.gz` | Extract and run `./helm`. |
| **macOS (Apple Silicon)** | `helm-osx-arm64.tar.gz` | Extract and run `./helm` *(CI-built; see [Status](#status))*. |

> **Unsigned binaries:** release builds are not currently code-signed, so Windows SmartScreen or macOS Gatekeeper may show a warning on first launch.

### Optional background collector

By default (`with_ui`), HELM samples in-process while the window is open. To keep 24h history and incident recording running in the background, open **Settings → Collection**, select **From login** or **Always on**, and click **Install** (HELM also detects outdated service binaries and offers one-click **Update** / **Uninstall**). Command-line install scripts are also available in [`packaging/`](packaging/):

| OS | With login session (no admin/root) | Always on (system service) |
|---|---|---|
| **Windows** | `packaging\windows\install-session-autostart.ps1` | `packaging\windows\install-service.ps1` (elevated PowerShell) |
| **Linux** | `packaging/linux/install.sh session` | `sudo packaging/linux/install.sh system` |
| **macOS** | `packaging/macos/install.sh session` | `sudo packaging/macos/install.sh system` |

See [`docs/collector.md`](docs/collector.md) for run modes, paths, security model, and IPC protocol details.

### Useful command-line options

```bash
helm --demo                 # synthetic data, no host sampling
helm --page processes       # open directly on a page (overview, processes, performance,
                            # network, storage, services, startup, users, hardware,
                            # history, incidents, power, activity, settings)
helm --collector            # spawn helm-collector as a child process
helm --in-process           # ignore any running collector and sample in-process
```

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
# Linux (x64) + optional AppImage
bash packaging/publish.sh linux-x64
bash packaging/linux/build-appimage.sh

# macOS (Apple Silicon)
bash packaging/publish.sh osx-arm64
```

Output lands in `packaging/out/<runtime>` (and `packaging/out/HELM-x86_64.AppImage`).

## Architecture

| Path | Responsibility |
|---|---|
| `src/Helm.Core` | Sensor model, sampler/engine, history store, process tracker, platform contracts. No OS calls. |
| `src/Helm.Platform.Windows` / `.Linux` / `.MacOS` | OS-specific backends (`IPlatformBackend`) using AOT-safe `[LibraryImport]` P/Invoke and `/proc`/`/sys`. |
| `src/Helm.Sensors.Nvml` | Optional NVIDIA NVML provider (Windows + Linux). |
| `src/Helm.Platform` | Composition root (`HelmPlatform.CreateServices()`). |
| `src/Helm.Runtime` | TOML settings, module switching, alert rules, incident recorder, `LocalSession`. |
| `src/Helm.Ipc`, `src/Helm.Collector` | Binary Unix-socket protocol, `RemoteSession`, and `helm-collector` executable. |
| `src/Helm.App` | Avalonia UI (`helm`), custom Skia graphs, depends only on `IHelmSession`. |
| `tools/Helm.SensorDump` | CLI tool to inspect all live sensors and per-provider sampling costs. |
| `tests/*` | xUnit unit, fixture, IPC fuzz/backpressure, and headless Avalonia UI tests. |

Further docs: [`docs/task-manager-design-spec.md`](docs/task-manager-design-spec.md), [`docs/sensors.md`](docs/sensors.md), [`docs/collector.md`](docs/collector.md).

## Status

- **Windows & Linux:** actively built, tested, and verified on real systems (Linux also verified in Docker and AppImage).
- **macOS:** compiles and builds via CI (`macos-15`), **untested on physical macOS hardware**.
- **Elevated paths** (Windows ETW per-app network traffic, WFP blocked connections, UAC firewall edits) have limited real-world testing and degrade cleanly when not elevated.
- **Note on the binary name:** if you already have Kubernetes `helm` on your `PATH`, keep HELM outside `PATH` or run it via its full path / AppImage.

## License

HELM is licensed under the **[MIT License](LICENSE)**.

Third-party libraries, bundled fonts (SIL Open Font License 1.1), NVIDIA `nvml.h` interface declarations, and the optional Linux AppImage wrapper retain their own licenses and notices — see [`THIRD-PARTY-NOTICES.md`](THIRD-PARTY-NOTICES.md).
