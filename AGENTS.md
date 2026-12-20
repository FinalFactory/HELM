# HELM — Project Rules

Cross-platform system monitor (Windows, Linux, macOS). C# / .NET 10, Native AOT, Avalonia UI.
Design: `docs/task-manager-design-spec.md`. Sensor architecture: `docs/sensors.md` (read before touching sensors or platforms).

## Goals that decide trade-offs

1. **Cross-platform.** Core code never calls the OS. Platform code lives only in `Helm.Platform.<Os>` behind interfaces.
2. **Small resource usage.** Collector targets: <0.1 % of one core in background, <30 MB. No per-tick allocations on the sampling path.
3. **Platform-specific features must work** without touching other platforms: register them as providers or features.
4. **Honest data.** Unavailable = NaN = dash in the UI. Never invent or default a value.

## Layout

| Path | Contents |
|---|---|
| `src/Helm.Core` | Sensor model, sampler/engine, standard providers, platform contracts. No OS calls. |
| `src/Helm.Platform.Windows` / `.Linux` / `.MacOS` | Backends (`IPlatformBackend`). |
| `src/Helm.Sensors.Nvml` | NVIDIA NVML provider (backend extension, Windows + Linux). |
| `src/Helm.Platform` | Composition root `HelmPlatform.CreateServices()`. |
| `src/Helm.Runtime` | Settings (TOML), modules, alerts, incidents wiring, `LocalSession` (in-process `IHelmSession`). |
| `src/Helm.Ipc`, `src/Helm.Collector` | Socket protocol, `RemoteSession`, `helm-collector` process. See `docs/collector.md`. |
| `src/Helm.App` | Avalonia UI (`helm`). Depends only on `IHelmSession`. `--demo` for synthetic data, `--page <key>` to open a page. |
| `tools/Helm.SensorDump` | Console tool: lists all sensors with live values and sampling cost. |
| `tests/*` | xUnit tests. Linux parsers are tested against fixtures so they run on any OS. |

## Commands

```bash
dotnet build HELM.slnx
dotnet test HELM.slnx
dotnet run --project tools/Helm.SensorDump -- --samples 3
dotnet publish tools/Helm.SensorDump -r win-x64 -c Release        # Native AOT; must stay warning-free
# Linux check from Windows (Docker Desktop). Copy the tree so host bin/obj stay untouched; headless UI tests need
# fontconfig in the SDK image. Tests run as root there (root-only paths run, a few user-only tests skip).
MSYS_NO_PATHCONV=1 docker run --rm -v "$PWD:/src:ro" mcr.microsoft.com/dotnet/sdk:10.0 bash -c \
  "apt-get update -qq && apt-get install -y -qq libfontconfig1 fonts-dejavu-core >/dev/null; mkdir -p /work && cd /src && \
   tar --exclude=./artifacts --exclude='*/bin' --exclude='*/obj' -cf - . | tar -xf - -C /work && cd /work && dotnet test HELM.slnx"
# Live app screenshots (Windows): powershell -File tools/scripts/shot.ps1 -Exe <helm.exe> -Arguments "--page processes" -Output <png>
```

## Rules

- **Warnings are errors** (`TreatWarningsAsErrors`, `AnalysisLevel=latest-recommended`). Fix, don't suppress; a suppression needs a comment saying why.
- **AOT-safe only:** `[LibraryImport]` (never `[DllImport]`), no reflection-based serializers, no `dynamic`, no runtime marshalling of complex types. Libraries keep `IsAotCompatible=true`.
- **Platform code** is marked `[SupportedOSPlatform("…")]`, and callers guard it with `OperatingSystem.Is…()`.
- **No elevation required** to start. Anything that needs admin/root degrades to "not available" plus a diagnostic.
- **Centralized math:** rates through `CounterRate`, CPU math through `CpuMath`, display through `SensorFormatter`, ids through `ComponentIds`. Never copy these calculations.
- **Enums `SensorKind`, `SensorRole`, `ComponentKind` are persisted:** append members only, never renumber.
- **Dependencies:** must be permissively licensed (MIT, BSD, Apache-2.0, MPL-2.0 file-level only after review). No GPL/LGPL/AGPL. Flag every new package, with its license, to the user.
- **Tests:** bug fixes start with a failing test. Linux parsing gets fixture tests; Windows-only tests skip themselves on other OSes.
- **Verification honesty:** macOS code cannot be run here (no Mac). Say "compiles, untested on macOS" rather than "works".

## Scoped rules

- `src/Helm.Platform.*/**`, `src/Helm.Sensors.*/**`: follow the provider checklist in `docs/sensors.md`.
