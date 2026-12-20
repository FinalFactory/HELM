# Hardware sensors: access options

Research for HELM sensor backends. Status: 2026-10-10. Scope: CPU/board temperatures, power, fans, voltages, DIMM, storage and GPU
sensors on Windows, Linux and macOS, judged against HELM's constraints: Native AOT, MIT-compatible permissive
dependencies only, no elevation needed to start, elevated collector optional (spec §10).

"Verified here" = measured on the dev machine (AMD Ryzen 9 9950X3D, Windows 11 Pro 26200, de-DE locale, **non-elevated**,
Memory Integrity/HVCI on, vulnerable driver blocklist on, RTX 4090 + Radeon iGPU, 3 NVMe + 4 SATA SSDs).
"Unverified" = from documentation or third parties only. License notes are engineering notes, not legal advice.

## 1. Measured on this machine (Windows, non-elevated)

| Probe | Result |
|---|---|
| `Get-Counter -ListSet` (localized: `Energiemessung` = **Energy Meter**, `Energieanzeige` = Power Meter, `Thermozoneninformationen` = Thermal Zone Information) | All three sets exist. |
| `\Energy Meter(*)\Power, Energy, Time` | 18 instances: `RAPL_Package0_PKG`, `RAPL_Package0_Core0_CORE` … `Core15_CORE`, `_Total`. Two samples 1 s apart: PKG **110.9–113.3 W** (CPU load 47 %); cores 1.8–11.1 W each (sum ≈ 75 W). `_Total\Power` = 0 (not meaningful). |
| Units (checked) | `Energy` = picowatt-hours (PKG delta 31,030,866,667 pWh over 1,007 ms = 110.9 W, equal to `Power`); `Power` = milliwatts (inferred from that match); `Time` = ms since boot. |
| EMI device interfaces (`pnputil /enum-interfaces /class {45BD8344-7ED6-49cf-A440-C276C933B053}`) | 16 present interfaces on the CPU's ACPI processor devices (driver `AmdPPM`, Microsoft in-box `cpu.inf` 10.0.26100.9278), plus **1 stale interface from a previously installed i9-13900KS** (`GenuineIntel_…Family_6_Model_183`). |
| Direct EMI IOCTLs (`CreateFile` GENERIC_READ + `IOCTL_EMI_GET_VERSION/METADATA/MEASUREMENT`) | **Works non-elevated.** EMI v2, OEM `Microsoft`, model `PPM`, 1 channel per core interface, the interface for core 0 has 2 channels (`RAPL_Package0_PKG`, `RAPL_Package0_Core0_CORE`). Unit 0 = pWh, AbsoluteTime in 100 ns (259,317,199,157 ≈ 7.2 h uptime). |
| Thermal zones (PDH) | Counter set exists, **0 instances** on this desktop. `MSAcpi_ThermalZoneTemperature` (WMI): "Nicht unterstützt" (not supported). |
| `\Power Meter(*)` | Set exists, 0 instances. |
| GPU via `D3DKMTQueryAdapterInfo(KMTQAITYPE_ADAPTERPERFDATA = 62)` | **Works non-elevated.** RTX 4090: 56.6 °C, power 18.6 % (of TDP), mem 10,502 MHz, fan 0 rpm; Radeon iGPU: 45.0 °C, 13.2 %. The RTX 4090 showed up under two LUIDs with identical values, so dedupe by PCI location. One adapter returned `STATUS_INVALID_PARAMETER`. |
| Disk temperature `IOCTL_STORAGE_QUERY_PROPERTY(StorageDeviceTemperatureProperty)` with access 0 | Works non-elevated on 2 of 4 SATA (28 °C, 42 °C) and 2 of 3 NVMe (48/48/38 °C sensors); Kingston NVMe returned error 1117; 2 SanDisk SATA returned error 1. |
| NVMe health log `StorageDeviceProtocolSpecificProperty` (NVMe log page 2) with access 0 | **Works non-elevated on all 3 NVMe** (composite temperature 45–49 °C, percentage used 0–5 %). |
| Kernel driver sensor stacks | No PawnIO, WinRing0 or HWiNFO service installed. `Win32_DeviceGuard.SecurityServicesRunning` = 2 (HVCI running); `CI\Config\VulnerableDriverBlocklistEnable` = 1. |

**Takeaway:** CPU package and per-core power is available on Windows **without a third-party driver and without admin**
through the in-box processor power management (PPM) driver's Energy Meter Interface. CPU temperatures are not. GPU temperature
and NVMe health are available driver-free too.

## 2. Windows options

| Option | Gives | License / closed-source | AOT | Elevation / driver | Maintenance (2025–26) | Risks |
|---|---|---|---|---|---|---|
| **EMI (Energy Meter Interface)**, via IOCTLs or PDH `\Energy Meter(*)\…` | RAPL energy: CPU package plus per-core (AMD here); per Microsoft docs any EMI device (Intel PPM, some SoC/battery meters). No temperatures. | OS API, no license issue | `[LibraryImport]` for SetupAPI/CfgMgr32 + `DeviceIoControl`, or PDH (already used). AOT-safe. | None. Verified non-elevated. | Win10+ (v2 since 1809) ([MS docs](https://learn.microsoft.com/en-us/windows-hardware/drivers/powermeter/energy-meter-interface), page 2017, updated 2025-07) | Channel names are vendor strings (`RAPL_Package0_PKG`) and need parsing. Stale interfaces of removed CPUs: enumerate *present* interfaces only. Intel channel set is **unverified** (only a stale interface seen). Microsoft could restrict access later (RAPL side channel, see §4). AMD RAPL is modeled by the SMU, not measured. |
| ACPI thermal zones (PDH `Thermal Zone Information`, WMI `MSAcpi_ThermalZoneTemperature`) | Firmware-defined zone temperature, often a board value, not CPU Tctl. | OS API | PDH is AOT-safe; WMI is not (COM interop). | PDH none; WMI needs admin. | — | Missing on many desktops (0 instances here). Some firmware reports constant values. Keep it as is (already in HELM), never label it "CPU". |
| D3DKMT adapter perf data | GPU temperature (0.1 °C), fan rpm, power as % of TDP, memory clock, for every WDDM 2.4+ GPU (vendor-neutral). | OS API (`gdi32` exports, documented in WDK `d3dkmthk.h`) | `[LibraryImport]`, blittable structs. AOT-safe. | None. Verified non-elevated. | [MS docs](https://learn.microsoft.com/en-us/windows-hardware/drivers/ddi/d3dkmthk/ns-d3dkmthk-_d3dkmt_adapter_perfdata) | Power is %, not W. Duplicate LUIDs. Values depend on what the GPU driver reports (fan 0 here). |
| Storage IOCTLs (`IOCTL_STORAGE_QUERY_PROPERTY`) | Disk temperature; full NVMe SMART/health log (temp, wear, media errors, power-on hours). | OS API | AOT-safe | None for the cases above (verified). SATA SMART attributes via `SMART_RCV_DRIVE_DATA` probably need admin (**unverified**). | — | Not all drives answer (see §1). Can wake sleeping HDDs, so mark it `SensorCost.High`. |
| **LibreHardwareMonitorLib** ([repo](https://github.com/LibreHardwareMonitor/LibreHardwareMonitor)) | Everything: CPU Tctl/Tccd/core temperatures, package power, Super I/O fans/voltages/temperatures (Nuvoton, ITE, Fintek…), EC, DIMM SPD temperatures (RAMSPDToolkit), storage, GPUs (NVAPI/NVML, ADL, IGCL), controllers. | **MPL-2.0**, file-level copyleft (see §2.1). Dependencies: DiskInfoToolkit and RAMSPDToolkit-NDD (MPL-2.0), HidSharp (Apache-2.0), System.Management/System.IO.Ports (MIT), Mono.Posix (MIT). | csproj sets `IsAotCompatible=true` but **suppresses IL2026/IL3050/IL2070/IL2075**. Code uses `[DllImport]` with runtime marshalling (`Marshal.PtrToStructure`, `Marshal.SizeOf(typeof…)`), **System.Management/WMI** (IPMI path), and reflection (`OpCode.cs` → Mono.Posix on Linux). Under HELM's rules (LibraryImport only, no WMI/COM, warnings as errors) it cannot be linked into the AOT collector without a fork. Actual AOT run behavior **unverified**. | Ring-0 sensors need the **PawnIO driver installed separately** plus admin. Without PawnIO: no board/CPU-temperature sensors. | Active: 0.9.6 stable 2026-02-14, 0.9.7-pre752 on 2026-10-09 ([NuGet](https://www.nuget.org/packages/LibreHardwareMonitorLib)). Switched WinRing0 → PawnIO (PR #1857). | Inherits PawnIO risks (below). Large dependency surface (HID, serial ports, WMI). |
| **PawnIO** ([pawnio.eu](https://pawnio.eu/), [driver](https://github.com/namazso/PawnIO), [modules](https://github.com/namazso/PawnIO.Modules)) | Signed, scriptable kernel driver: loads small Pawn bytecode modules (AMDFamily17, RyzenSMU, IntelMSR, LpcIO, SmbusI801/PIIX4, …) that expose only specific hardware operations, instead of raw port/MSR/physical memory access. | Driver **GPL-2.0+ with exception** for "independent modules that communicate with PawnIO solely through the device IO control interface". Modules **LGPL-2.1**. Alternative licensing: admin@namazso.eu. | User side is plain `CreateFile(\\?\GLOBALROOT\Device\PawnIO)` + `DeviceIoControl` (LoadBinary, Execute). Trivially AOT-safe. | Kernel driver; installed by the official setup (winget `namazso.PawnIO`, 2.2.0 released 2026-03-15). User code needs **admin** (per OpenRGB's port; exact device ACL **unverified**). | Active (driver repo pushed 2026-08-14). | **FACEIT anti-cheat blocks it** because of its signing certificate ([PawnIO.Setup#1](https://github.com/namazso/PawnIO.Setup/issues/1), [FanControl#3537](https://github.com/Rem0o/FanControl.Releases/discussions/3537)). Vanguard/Javelin status unknown. Signature type (attestation vs WHQL) and HVCI behavior **unverified**. |
| WinRing0 | Raw port, MSR and PCI access | GPL-2.0 driver, abandoned | — | Kernel driver | Dead | **CVE-2020-14979**; Defender flags it as `HackTool:Win32/Winring0` / `VulnerableDriver:WinNT/Winring0` since 2025 (March reports, wider rollout ~2025-09) ([Slashdot](https://it.slashdot.org/story/25/03/14/1351225/windows-defender-now-flags-winring0-driver-as-security-threat-breaking-multiple-pc-monitoring-tools), [Neowin](https://www.neowin.net/news/windows-1110-is-flagging-winring0-on-your-pc-monitoring-fan-control-apps-heres-why/)). **Avoid.** |
| OpenHardwareMonitor | LHM's predecessor | MPL-2.0 | Old .NET Framework | WinRing0 | Last tag 0.9.6; repo last pushed 2024-07-13 | Dead, WinRing0. **Avoid.** |
| HWiNFO shared memory | Read every sensor HWiNFO sees | Proprietary. Free version: personal/non-commercial only, shared memory limited to 12 h. Commercial use needs Pro (Engineer/Corporate) ([hwinfo.com](https://www.hwinfo.com/?p=1212)). Terms for third-party apps that read the shared memory: **unverified**. | Shared memory read with blittable structs, AOT-safe | User must run HWiNFO (its own driver) | Active | Ties HELM to a third-party paid app. Fine as an **opt-in "import from HWiNFO" provider** only, never as a requirement. |
| AMD Ryzen Master Monitoring SDK ([AMD](https://www.amd.com/en/developer/ryzen-master-monitoring-sdk.html)) | Ryzen CPU temperatures, clocks, power, memory metrics | Proprietary. Headers and objects reportedly not redistributable ([RyzenMasterBindings](https://github.com/L3tum/RyzenMasterBindings)). EULA not read (download-only). | C++ API: wrapper needed | Ryzen Master driver plus admin (**unverified**) | Security bulletins [AMD-SB-9004](https://www.amd.com/en/resources/product-security/bulletin/amd-sb-9004.html) and [AMD-SB-9020](https://www.amd.com/en/resources/product-security/bulletin/amd-sb-9020.html) (driver use-after-free CVE-2026-0465) | Vulnerable-driver class risk, restrictive EULA. **Avoid.** |
| Intel Power Gadget / Intel PCM | Intel package power/energy | Power Gadget EOL 2023-10 ([Intel](https://www.intel.com/content/www/us/en/developer/archive/tools/power-gadget.html)); PCM is BSD-3 but needs an MSR driver on Windows | — | Driver | — | Use EMI instead. |

### 2.1 What MPL-2.0 requires when linking LHM from closed source

- LHM files stay MPL-2.0. Modifications to *those files* must be published under MPL-2.0 (file-level copyleft). HELM's own files can
  stay proprietary ("Larger Work", MPL §3.3).
- When distributing binaries (including LHM code compiled into an AOT executable), tell recipients where the LHM source code is and
  make it available (MPL §3.2), and keep the license notices.
- MPL-2.0 is compatible with a later GPL/LGPL/AGPL release (secondary licenses) and coexists with MIT/Apache, so it does not block
  a later open-source release.
- The PawnIO module blobs that LHM embeds are **LGPL-2.1**. Redistributing them brings LGPL duties (source offer, replaceability).
  Embedding them inside a single AOT binary makes replaceability awkward. Ship them as separate files in the optional component
  (needs legal review).

## 3. Kernel-driver sources and the elevated collector

The design spec (§10) makes the collector the only process that may run elevated, so ring-0 data fits there as an **optional,
separately installed component**:

```
helm-collector (AOT, service, may be elevated)
  └── provider "windows.pawnio"  → registered only if \Device\PawnIO opens; else AddDiagnostic("PawnIO not installed")
        ├── AMD family 17h+ module   → Tctl/Tccd (SMN), via a small HELM-owned client (DeviceIoControl, ~100 lines)
        ├── LpcIO module             → Super I/O fans/voltages/temps (chip register maps are the hard part; port from LHM = MPL files)
        └── SMBus module             → DDR5 SPD5118 DIMM temperatures
```

| Question | Finding |
|---|---|
| Write our own driver? | **No.** Kernel drivers for Windows 10/11 need Microsoft's signature, through Partner Center with an **EV certificate**. Microsoft's own page (2026-03-23) now calls attestation signing "for testing purposes only"; production means WHCP/HLK, and Windows Server ≥ 2016 loads only HLK-signed drivers ([signing options](https://learn.microsoft.com/en-us/windows-hardware/drivers/dashboard/driver-signing-offerings), [requirements](https://learn.microsoft.com/en-us/windows-hardware/drivers/dashboard/code-signing-reqs)). A generic I/O driver is exactly what gets blocklisted. |
| HVCI / Memory Integrity | On by default on most new Windows 11 devices. It enforces the **Microsoft vulnerable driver blocklist** (also on by default since Windows 11 22H2; updated quarterly and through monthly updates) ([MS block rules](https://learn.microsoft.com/en-us/windows/security/application-security/application-control/app-control-for-business/design/microsoft-recommended-driver-block-rules), 2026-05). Criteria include drivers that "circumvent the Windows Security Model", i.e. raw MSR/port/physical memory access. WinRing0 is the cautionary example. |
| Why PawnIO instead | Third-party signed and maintained. Its modules restrict what user mode can do. LHM, FanControl and OpenRGB all moved to it, so it is the de-facto shared driver and users may already have it. HELM should **detect** it, not bundle it. Let the user install it from the official installer or winget. |
| Anti-cheat / AV | Any kernel hardware-access driver can be blocked by anti-cheat (FACEIT blocks PawnIO today). Defender flags vulnerable drivers. Keep the ring-0 provider off by default, and show "requires PawnIO (may conflict with FACEIT)" in the UI. |
| UI process | Never loads the driver; it only sees the collector's values. |

## 4. Linux

| Source | Gives | Access | Notes |
|---|---|---|---|
| hwmon `/sys/class/hwmon` (already used) | k10temp, coretemp, nct6775/it87 (Super I/O), amdgpu, nvme, drivetemp, spd5118/jc42 | world-readable (0444) for most attributes | Super I/O often needs a module and `acpi_enforce_resources=lax`; that's the user's choice, report it as a diagnostic. |
| **k10temp on Zen 5** | Tctl plus Tccd1..n | non-root | Kernel source supports Family 1Ah: models 00–1Fh (Turin) and **40–4Fh "Zen5 Ryzen Desktop"** (9950X3D = family 1Ah, model 44h), CCD offset 0x308 ([k10temp.c](https://github.com/torvalds/linux/blob/master/drivers/hwmon/k10temp.c)). The [docs page](https://docs.kernel.org/hwmon/k10temp.html) still lists only up to 19h. Kernel version that added model 40–4Fh: **unverified**. No voltage/current (removed upstream). |
| RAPL powercap `/sys/class/powercap/intel-rapl:*/energy_uj` | Package/core (AMD 17h/19h/**1Ah**), package/core/uncore/DRAM/psys (Intel) | **root only**: `energy_uj` mode is `S_IRUSR` ([powercap_sys.c](https://github.com/torvalds/linux/blob/master/drivers/powercap/powercap_sys.c)), since the PLATYPUS fix **CVE-2020-8694** (5.10) ([Ubuntu](https://ubuntu.com/security/CVE-2020-8694)) | Collector provider: available when elevated, otherwise a diagnostic. `max_energy_range_uj` wraps, so use `WrappingCounter`. |
| perf `power` PMU (`energy-pkg`, `energy-cores`) | Same counters | `perf_event_paranoid ≤ 0` or CAP_PERFMON (system-wide event) | Alternative for setups where the user grants CAP_PERFMON to the collector. |
| amd_energy (hwmon) | Per-core energy on Zen | — | **Removed from mainline** (absent from hwmon Kconfig; removal ~5.13 after CVE-2020-12912, date **unverified**). Use RAPL. |
| zenpower / zenpower3 / [zenpower5](https://github.com/mattkeenan/zenpower5) | SVI2 voltages/currents, power | out-of-tree DKMS, **GPL-2.0**, conflicts with k10temp (must blacklist it) | zenpower5 last pushed 2026-01; reported build breaks on kernel 7.2 (AUR comments). Read its hwmon output if present (no linking, no license issue). Never recommend installing it. |
| NVMe | Temperature (hwmon, 0444) | non-root | SMART/health log via `NVME_IOCTL_ADMIN_CMD` Get Log Page needs **CAP_SYS_ADMIN**; unprivileged passthrough allows only some Identify CNS ([ioctl.c](https://github.com/torvalds/linux/blob/master/drivers/nvme/host/ioctl.c)). Collector-only. |
| SATA | Temperature via `drivetemp` hwmon (module must be loaded) | non-root | SMART attributes via SG_IO ATA pass-through need root/CAP_SYS_RAWIO (**unverified** exact capability). smartmontools is GPL-2.0, so don't link or copy it. |
| DDR5 DIMM | `spd5118` hwmon driver | non-root once bound | Often needs the i2c bus driver loaded (`i2c-piix4`/`i2c-i801`). |
| lm-sensors | — | — | libsensors is **LGPL-2.1+**, tools GPL-2.0. HELM reads sysfs directly, so no linking, no obligation. Don't copy its chip configuration database (`sensors.d` labels/compute rules) without a license review. |

## 5. macOS

| Source | Gives | Access | License of reference code | Notes |
|---|---|---|---|---|
| **IOHIDEventSystemClient** (private symbols exported from IOKit) | Apple Silicon temperature sensors (`kIOHIDEventTypeTemperature` = 15), some power events | non-root (**unverified here**: no Mac) | [stats](https://github.com/exelban/stats) **MIT** (v3.0.20, 2026-10-04). Its `bridge.h` says it is "based on" [MenuMeters](https://github.com/yujitach/MenuMeters), which is **GPL-2.0**. Reimplement from the declarations; don't copy `reader.m`. | Sensor names are opaque per SoC (e.g. `PMU tdie*`). Needs a per-chip mapping table. |
| **IOReport** (private `libIOReport.dylib`) | CPU/GPU/ANE energy (Energy Model group), residencies, frequencies | non-root | [macmon](https://github.com/vladkens/macmon) **MIT**, Rust (v0.9.0, 2026-10-07), "runs without sudo". macmon warns that macOS 27 hides CPU/ANE power behind undocumented CLPC channels. | Highest breakage risk on OS updates. |
| AppleSMC (IOKit user client) | Intel Macs: all temps/fans/power keys. Apple Silicon: fans, some power/temperature keys (key sets change per SoC) | non-root for reads (reported by stats/macmon users; **unverified**). Writes (fan control) need a privileged helper. | [SMCKit](https://github.com/beltex/SMCKit) MIT, **Intel-only, unmaintained** (last push 2020-03) | Uses public IOKit calls but an undocumented protocol. |
| `powermetrics` | CPU/GPU/ANE power, thermal pressure | **root** | Apple tool | The `smc` sampler is gone on Apple Silicon; it gives thermal pressure only, not °C. Collector-only fallback; spawning a process per tick conflicts with the cost budget. |

**Distribution:** Mac App Store forbids private APIs (Guideline **2.5.1**), requires the sandbox, and forbids root escalation
(**2.4.5 (i), (v)**) ([guidelines](https://developer.apple.com/app-store/review/guidelines/)), so **HELM cannot ship in the
Mac App Store**. Developer ID + notarization is an automated malware/signing/hardened-runtime check, not App Review, and private
API use does not block it (Apple doc text not retrievable here; **unverified wording**). AOT: call private symbols through
`NativeLibrary.TryLoad` + function pointers, the same pattern as NVML. Only a Mac can test this.

## 6. GPU vendor libraries

| Library | Gives | License | Closed source | Later open source | AOT | Notes |
|---|---|---|---|---|---|---|
| **NVML** (already in HELM, loaded from the driver) | Temperature, power (W), clocks, fans, utilization, memory | Header: "royalty-free license to use this code in individual and commercial software". Any such use must include the **disclaimer and U.S. Government End Users notice in user documentation and in internal code comments** ([nvml.h via go-nvml](https://github.com/NVIDIA/go-nvml)). Not redistributing the library is fine. | Yes | Yes (many OSS users) | Function pointers, AOT-safe | **Action:** add NVIDIA's notice to the NVML interop source and to the product docs/third-party notices. |
| AMD ADL (`atiadlxx.dll` from the driver) | AMD GPU temperatures, fans, power, clocks (legacy, used by LHM) | Headers **MIT** ([display-library](https://github.com/GPUOpen-LibrariesAndSDKs/display-library), release 18.0, 2025-04-11) | Yes | Yes | `[LibraryImport]` + blittable structs | Legacy API, still shipped. Preferred AMD path on Windows. |
| AMD ADLX | Modern AMD GPU API (C++ vtables) | **AMD SDK License Agreement** (PDF in [repo](https://github.com/GPUOpen-LibrariesAndSDKs/ADLX), v2.0 2026-09-20): use "solely with AMD hardware"; distribution must be under an **EULA with mandatory terms** (no reverse engineering, AMD as third-party beneficiary, export clauses); **§4(f) forbids use that requires a Free Software License** | Possible, but EULA burden | **Conflicts** with a copyleft release | Feasible via function-pointer vtables | **Avoid.** On Windows, D3DKMT and ADL cover the basics. |
| Intel IGCL (Control Library) | Intel GPU power/temperature/frequency on Windows | **Intel Software License Agreement** ([LICENSE](https://github.com/intel/drivers.gpu.control-library/blob/master/LICENSE)): redistribute "solely for use on Intel platforms", no reverse engineering, notice reproduction | Yes, with notice | Proprietary terms on derived bindings; review needed | Blittable, feasible | Optional, low priority. D3DKMT gives the temperature already. |
| Intel Level Zero Sysman | Intel GPU telemetry (Windows + Linux) | Loader **MIT** ([level-zero](https://github.com/oneapi-src/level-zero), v1.34.0, 2026-09-17) | Yes | Yes | Function pointers | Linux: i915/xe hwmon already gives power/energy through sysfs. Low priority. |
| amdgpu / i915 / xe hwmon (Linux) | Temperature, power, energy, fan | Kernel ABI | — | — | — | Already covered by the hwmon provider. |

## 7. .NET libraries

| Package | License | AOT | Verdict |
|---|---|---|---|
| LibreHardwareMonitorLib 0.9.6 / 0.9.7-pre | MPL-2.0 | Claims `IsAotCompatible` but suppresses trim/AOT warnings; WMI, DllImport marshalling, reflection (see §2) | Don't link into the AOT collector. Use as a **reference** (MPL files may be ported with notices kept), or host it in a separate non-AOT helper process if full coverage is ever needed. |
| HidSharp 2.6.4 | Apache-2.0 | unknown | Only relevant through LHM. |
| **Tomlyn** 2.10.1 (2026-07-02) | **BSD-2-Clause** | **AOT/trim-friendly** via in-package source generator (`TomlSerializerContext`). Reflection serialization off by default on NativeAOT publish ([repo](https://github.com/xoofx/Tomlyn)). | Good fit for the TOML config (spec §11). Flag as a new dependency when adopted. |
| No sensor library found that is AOT-clean and permissively licensed. | — | — | Write the small readers ourselves (EMI, D3DKMT, storage IOCTLs, PawnIO client are each ~100–200 lines). |

## 8. Recommendation for HELM

Ranked within each platform. "Collector-only" = registers only when the collector runs elevated, otherwise `AddDiagnostic`.

**Windows**
1. **EMI provider**: CPU package and per-core power/energy, driver-free and non-elevated (verified on Zen 5). Enumerate present
   `GUID_DEVICE_ENERGY_METER` interfaces and read `IOCTL_EMI_GET_MEASUREMENT` (pWh, 100 ns), with rates through `CounterRate`.
   Use direct IOCTLs rather than PDH: no locale names, no PDH overhead, and the channel metadata gives the names. Map `RAPL_Package{n}_PKG` → `cpu/{n}` package power,
   `…_Core{k}_CORE` → `cpu/{n}/core/{k}/power`. Expose other channels (DRAM/PSYS, if any) generically. Verify on an Intel machine.
2. **D3DKMT GPU provider**: temperature, fan and power % for every GPU vendor, driver-free. Merge onto `gpu/pci-…` with NVML; NVML wins for watts.
3. **Storage health provider**: NVMe health log and disk temperatures via `IOCTL_STORAGE_QUERY_PROPERTY` (non-elevated, verified).
   Mark it `SensorCost.High` for HDDs.
4. **Optional PawnIO provider (collector-only, off by default)**: CPU Tctl/Tccd, Super I/O fans/voltages, DIMM temperatures through
   a HELM-owned DeviceIoControl client, with LGPL module files shipped separately. Detect PawnIO and never install it silently.
   Before shipping: legal review of the LGPL module redistribution and of porting MPL Super I/O code from LHM; warn about FACEIT.
5. Keep ACPI thermal zones as they are. Add the AMD ADL GPU provider only if D3DKMT turns out insufficient.

**Linux**
1. Keep hwmon as the main source (k10temp covers Zen 5 Tccd; nvme, drivetemp, spd5118, amdgpu all non-root).
2. **RAPL powercap provider (collector-only)**: package/core energy for Intel and AMD (incl. 1Ah).
3. NVMe SMART via admin ioctl (collector-only). SATA SMART later.
4. Read zenpower/zenpower5 hwmon output if present, without special handling. Don't depend on it.

**macOS** (needs a Mac or CI runner to verify)
1. IOHIDEventSystemClient temperatures (non-root), with a per-SoC mapping table.
2. IOReport energy (non-root). Treat as best-effort, expect breakage on OS updates, and report a diagnostic when channels are missing.
3. AppleSMC reads (fans; Intel Macs fully). Skip `powermetrics` except as an explicit diagnostic tool.
4. Ship with Developer ID + notarization only. App Store is out because of the private APIs.

**Keep optional (separate, user-installed or user-enabled):** PawnIO ring-0 provider; HWiNFO shared-memory import (needs the
user's own HWiNFO license for commercial use); Intel IGCL / Level Zero.

**Avoid:** WinRing0 and any WinRing0-derived driver; writing a HELM kernel driver; OpenHardwareMonitor; linking
LibreHardwareMonitorLib into the AOT collector; Ryzen Master SDK; ADLX (EULA and anti-FOSS clause); WMI-based sensors; linking libsensors or smartmontools.

## 9. Open points

- Intel EMI channel set on Windows (expect PKG/CORE/DRAM/PSYS). Test on an Intel machine.
- PawnIO: signature type, behavior under HVCI, device ACL (admin only?), and whether redistributing its module blobs fits HELM's policy.
- Whether notarization rejects any private-API usage (expected: no).
- Exact Linux kernel versions: k10temp family 1Ah model 40–4Fh; amd_energy removal.
