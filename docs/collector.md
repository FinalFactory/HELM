# HELM collector

The collector (`helm-collector`) samples sensors, keeps the history, evaluates alerts and serves all of it to HELM
windows over a local socket (spec section 10). The UI never needs to sample itself when a collector runs; it talks to
the collector through `RemoteSession`, which implements the same `IHelmSession` as the in-process `LocalSession`, so no
view knows the difference.

| Piece | Where |
|---|---|
| Protocol, server, client | `src/Helm.Ipc` (`Protocol/`, `Server/CollectorServer`, `Client/RemoteSession`) |
| Executable | `src/Helm.Collector` (`helm-collector`, Native AOT, no console window on Windows) |
| App startup | `src/Helm.App/AppSession.cs`, `StartupOptions.cs` |
| Service files and publish scripts | `packaging/` |
| Tests | `tests/Helm.Ipc.Tests` |

## Run modes

The run mode is a setting (`collection.run_mode`) and chooses who starts the collector. **A collector that already
runs is always used by the app** (it has the history), whatever the mode says.

| Mode | Collector lifetime | Started by | App without a running collector |
|---|---|---|---|
| `with_ui` (default) | With the window | Nobody (in-process), or the app with `--collector` | Samples in-process (fastest start). With `--collector`: starts `helm-collector --run-mode with-ui --parent-pid <app>` as a child that exits when the app exits. |
| `with_session` | Login to logout | Autostart (below), or the app on first start | Starts `helm-collector --run-mode with-session`, which keeps running after the app closes. |
| `always_on` | Boot to shutdown | System service (below) | Samples in-process and shows "collector: in-process (service not running)". |

If anything fails (no executable, the collector does not answer within 5 s), the app falls back to in-process
sampling and says why in the status bar label. The status bar shows the collector as `collector: in-process`,
`collector: child (pid N)`, `collector: session (pid N)`, `collector: service (pid N)` or `disconnected`.

App options: `--collector` (start a child collector in mode "with UI"), `--in-process` (ignore running collectors),
`--socket <path>`, `--demo`.

### Collector command line

```
helm-collector [--run-mode with-ui|with-session|always-on] [--socket <path>] [--foreground]
               [--parent-pid <pid>] [--settings <file>] [--history <file>] [--log <file>]
               [--accept-changes] [--service] [--help]
```

- Without `--run-mode` it is a user collector started by hand (role "foreground").
- `--foreground` also logs to the terminal (on Windows it attaches to the terminal it was started from) and stops on
  Ctrl+C.
- **Single instance:** if a collector already answers on the socket, the new one logs that and exits with 0. An
  exclusive lock file (`<socket>.lock`) closes the race between two collectors starting at once; a socket file left by
  a crashed collector is replaced. Under the Windows service manager (`--service`) a held lock with no collector
  answering is a failure (exit 1), so the service's recovery actions start it again.
- **Stopping:** SIGTERM, SIGINT and SIGQUIT (Linux, macOS, Ctrl+C on Windows) stop it in order: clients are
  disconnected, the history is flushed, the socket file is removed. Under the Windows service manager, "stop" and
  "shutdown" do the same. A "with UI" child also stops when its parent process exits. A window-less Windows collector
  started at login has no signal to receive and is ended at logoff; its history is a memory-mapped file, which Windows
  writes back anyway.
- **Log:** a small rolling file (`collector.log`, at most 512 KiB plus one previous file `collector.log.1`) with
  start, stop, connections and errors, never per sample. Diagnostics that appear or go away (the budget governor
  slowing down, a module failing) are logged once a minute.
- Exit codes (`CollectorExitCodes`): 0 stopped normally or another collector serves the socket, 1 failed (see the
  log), 2 bad arguments, 3 restart requested (see below).

### Restart ("Restart and apply")

A client sends `RestartCollector` so a native module's memory (NVML) is released without restarting the app
(`RemoteSession.CanRestartCollector` / `RestartCollector()`; `IHelmSession.TryRestartCollector(out failure)` also
returns the collector's refusal reason). The collector answers, then stops in order (clients
disconnected, history flushed, socket removed, instance lock released) and exits with code 3. Who starts the new one:

| Collector | Restart | How |
|---|---|---|
| Child ("with UI") or session collector without a supervisor | offered | It starts its successor itself with the same arguments (`CollectorLaunch.Relaunch`) after releasing the socket, then exits. A child keeps `--parent-pid`, so it still ends with the app. |
| Under systemd (`INVOCATION_ID` set and the parent is `systemd`) or launchd (`XPC_SERVICE_NAME` set, parent pid 1) | offered | Exit code 3 is a failure for `Restart=on-failure` and for `KeepAlive`/`SuccessfulExit=false`, so the supervisor starts it again (after `RestartSec=5` with the shipped units; launchd throttles to about 10 s). |
| Windows service (`--service`) | not offered | Service recovery actions only follow failures unless the failure-actions flag is set. |
| Started by hand (role "foreground") | not offered | |
| System service that does not accept changes | refused | Same rule as settings and process actions. |

`CollectorLaunch` removes `INVOCATION_ID` and `XPC_SERVICE_NAME` from the collectors it starts, so a child never
takes itself for a supervised one. `RemoteSession` reconnects by itself (every 0.1–5 s) and restores its interactive
state, process visibility and sensor requests. Measured on Windows (Native AOT child collector, 2026-10-11): request
answered after 3 ms, old process exited with 3 after 0.3 s, session reconnected to the new process after 0.9 s, first
CPU value after 1.7 s (`LiveCollectorTests.Real_child_collector_restarts_and_the_session_reconnects`).

## Updating the app and collector

HELM has no automatic binary updater. Publishing builds both executables together, but does not replace an
installed service or restart a running collector. Updating only `helm.exe` leaves that collector on its old build.
"Restart and apply" applies settings/module changes; it does not install a new executable.

On Windows, the service installer copies `helm-collector.exe` into `%ProgramFiles%\HELM`; it does not run the copy
next to the app. To update an existing service while preserving its account, arguments and recovery settings, use
an elevated PowerShell to stop `helm-collector`, replace the executable at its registered service path with the
new published collector, and start the service again. Keep the settings and history in `%ProgramData%\HELM`.
Re-running `install-service.ps1` instead recreates the service using the supplied options (including its default
account and change permissions), so it is not an update that preserves the existing service configuration.

Under systemd or launchd, stop the collector using its supervisor, replace its installed executable and start it
again. For an unsupervised session collector, stop the old collector and launch the new one. Publish the app and
collector from the same build. A connected app reconnects automatically after a service restart; the interruption
in collection remains a history gap. Updating the service does not update the app executable either.

## Paths

| | User collector (`with_ui`, `with_session`) | System service (`always_on`) |
|---|---|---|
| Socket, Windows | `%LOCALAPPDATA%\HELM\collector.sock` | `%ProgramData%\HELM\collector.sock` |
| Socket, Linux | `$XDG_RUNTIME_DIR/helm/collector.sock` (fallback `~/.local/state/helm/collector.sock`) | `/run/helm/collector.sock` |
| Socket, macOS | `~/Library/Application Support/HELM/collector.sock` | `/var/run/helm/collector.sock` |
| Settings | The user's settings file (`HelmPaths`) | Windows `%ProgramData%\HELM\settings.toml`, Linux `/etc/helm/settings.toml`, macOS `/Library/Application Support/HELM/settings.toml` |
| History, log | `HelmPaths.StateDirectory` (`%LOCALAPPDATA%\HELM`, `~/.local/state/helm`, `~/Library/Application Support/HELM`) | Windows `%ProgramData%\HELM`, Linux `/var/lib/helm`, macOS `/Library/Application Support/HELM` |
| Next to the history | `process-history.bin` (+ `.names`, `history.process_history_megabytes`, default 8 MiB), `incidents.bin` (the last 100 incidents, versioned binary, at most 1 MiB), `network-activity.bin` (per-application traffic, fixed 8 MiB, about 140 applications) + `network-activity.connections` (connection log and application names, at most 10,000 entries, versioned binary written atomically at most once a minute; a damaged file is reported and replaced) | same |

On Linux and macOS the files HELM creates there are `0600` and the folders it creates `0700`; the default state
folder is made `0700` also when an older version created it `0755` (`PrivateFiles`, `HelmPaths.CreateStateDirectory`).
They hold every application's paths and usage over time.

`CollectorPaths` (Helm.Ipc) is the one place that knows these locations. Socket paths must be absolute and at most
103 bytes (the `sun_path` limit of macOS).

## Security

- **Local only.** The transport is a Unix domain socket (AF_UNIX, also on Windows 10 1803+); there is no network
  listener.
- **User collector: only its user can connect.**
  - Linux, macOS: the socket file is `0600`; a directory HELM creates (and the default HELM directories) is `0700`. A
    directory chosen with `--socket` that already exists is left as it is, the socket file is still `0600`.
  - Windows: the socket lives below `%LOCALAPPDATA%`, whose inherited ACL grants only the user, SYSTEM and
    Administrators. Verified by `SecurityTests.Windows_user_socket_inherits_an_owner_only_acl`. Windows requires write
    access to the socket file to connect (verified by `SecurityTests.Windows_connect_needs_write_access_to_the_socket_file`),
    so read access alone is not enough to talk to a collector.
- **System service: members of a group can read; nobody can change things through it by default.**
  - Linux, macOS: socket `0660` and directory `0750`, owned by group `helm` (the install scripts create the group; add
    users with `usermod -aG helm` or `dseditgroup`). The collector sets the group itself when the group exists, because
    on macOS a new file takes the group of its directory.
  - Windows: before the service writes anything to `%ProgramData%\HELM` (the log first), it creates or takes over the
    folder (`SystemDirectorySecurity.TrySecure`): a protected ACL with SYSTEM and Administrators full control, the
    service account modify (LocalService), and authenticated users only the right to read the folder's permissions
    and attributes, without inheritance, so no user can read the history or open the lock file. Any user may create
    folders in `%ProgramData%`; a folder or file someone else created first gets a trusted owner and only the
    folder's permissions, and a folder that is a junction or link is refused (the service does not start and says why
    on stderr). `install-service.ps1` applies the same ACL before it starts the service. The socket file additionally
    grants authenticated users write access so they can connect.
  - Because any of those users may connect to a collector that may run elevated, the service refuses settings and
    module changes and process actions from clients (`AcceptsChanges = false` in the welcome; the UI shows the
    reason). Edit the system settings file as administrator instead, or install with `--accept-changes` on a
    single-user machine.
  - Changing the firewall (`BlockProgram`, `RemoveFirewallRule`) follows the same rules as service control: refused
    by a collector that does not accept changes, and through a system collector allowed only for root, SYSTEM or an
    elevated administrator. A system collector that itself runs without administrator rights (`-Account
    LocalService`) refuses them for every client: the change would need an elevation prompt, and a service has no
    desktop to show it on (`CollectorServerOptions.IsPrivileged`). Such a client reads `Firewall` with `can modify`
    false and a note saying why.
  - Starting and stopping services through a system collector also needs an authorized client, even with
    `--accept-changes`: the collector reads the connection's peer credentials (`SO_PEERCRED` on Linux,
    `LOCAL_PEERCRED` on macOS, `SIO_AF_UNIX_GETPEERPID` plus the process token on Windows) and allows only root, SYSTEM
    or an elevated administrator; a client it cannot identify is refused with the reason. The welcome's
    "can control services" capability is per client.
  - "That was slow just now" from a read-only client of a system collector is limited to one per 10 s and 20 per
    connection, and marks have their own quota of 20 in the incident list, so they cannot push out detected
    incidents.
- **The app checks the collector before trusting it.** `CollectorIdentity.Verify(socket, scope)` (or
  `RemoteSessionOptions.ExpectedScope`, checked on every connect and reconnect): the socket file belongs to the
  current user (user collector) or to SYSTEM/Administrators/LocalService/root (system collector), its folder cannot be
  changed by other users (Windows: no other account may write, delete in or re-permission it; Unix: not group- or
  world-writable unless sticky), and the welcome reports the expected role (`service` for the system socket;
  `child`, `session` or `foreground` for the user socket). Otherwise the app treats the socket like one nobody
  answers on, with the reason.
- **Validated boundary.** Every frame length is checked before anything is allocated (4 MiB from clients, 64 MiB from
  the collector), every list count against the bytes that remain, every enum against its defined values, strings as
  strict UTF-8, times against their range, catalogs for unique ids and `{component}/{key}` sensor ids. A malformed
  message closes that one connection; the collector keeps serving others. `FuzzTests` feed random, truncated and
  bit-flipped messages to every decoder and garbage over a real socket.
- **Resource limits per client:** at most 16 clients, 32 MiB of queued ordered messages per client (frames are
  replaced, not queued), 4096 sensor requests, a 5 s handshake deadline. Before its hello is accepted a connection
  may send at most 4 KiB, at most 16 connections may be in their handshake at once (further ones are closed), and
  frame buffers grow with the bytes that actually arrive, not with the length a peer announces (measured before:
  112 idle connections announcing 4 MiB each raised the collector's private memory from 18 to 473 MiB).
- **History reads** ask for at most 262,144 points per request (`IpcProtocol.MaxHistoryPointsPerRequest`, about
  9 MB of reply). The collector answers a larger, well-formed request with an `Error` (unsupported) and keeps the
  connection; `RemoteHistory` splits large tiers into chunks of 65,536 buckets and sends them in several requests.

## Protocol (version 1)

Every message is one frame, little-endian:

```
u32 length (bytes after this field) | u16 type | u32 correlation id | payload
```

Requests carry a non-zero correlation id; the reply repeats it with type `request | 0x8000`, or type `Error`. Pushes
and commands use id 0. Strings are `i32 byte length` + UTF-8 (`-1` = null); lists are `i32 count` + items; times
are `i64 UTC ticks` + `i16 offset minutes`; durations `i64 ticks`; values `float64` (NaN = unavailable). Readers
ignore trailing bytes, so a later version can append fields. All encoders and decoders are in
`Helm.Ipc.Protocol.MessageCodec`; no reflection.

| Type | Direction | Payload |
|---|---|---|
| `Hello` (1) | C→S, first | `u32 "HELM"`, `u16 min version`, `u16 max version`, client name, `u32 flags` (1 = push processes) |
| `Welcome` (2) | S→C | version, elevated, role, pid, platform, host facts, history tiers, has process control, accepts changes; appended: `u32` capabilities (1 = can control services, 2 = can restart) |
| `Error` (3) | S→C | `u16 code` (unsupported, refused, failed, version mismatch, busy, malformed), message |
| `Catalog` (10) | push on connect and on every catalog version change | version, components (id, kind, name, parent, properties), sensors (id, name, kind, role, cost, component, provider) |
| `Frame` (11) | push per tick | catalog version, sequence, time, one `float64` per sensor |
| `Processes` (12) | push on change (if subscribed) | time, fields, processes; appended: one command line (or null) per process; appended after that: `i32` fields that could not be read, per process; appended after that: per process a flag and, when set, its Task-Manager-level values (`ProcessExtendedInfo`: CPU time, peak working set, memory deltas, page fault rate, commit, pools, priority, session, I/O other and operation rates, status, GUI objects, GPU percent/engine/memory, network rates, elevated, architecture, description); appended after that: per process a flag (must match the extended flag) and, when set, the cumulative counters (seven `u64`: I/O read/write/other bytes and operations, page faults); appended after that: per process a flag (must match the extended flag) and, when set, the session user and the services (two nullable strings) |
| `Settings` (13) | push on connect and change; also a request | settings file text (TOML) |
| `Modules` (14) | push before every `Settings`; also a request | module states |
| `Alerts` (15) | push per alert change; also a request | changed alert (optional), current list; appended: `u8` severity of the changed alert, then one per alert |
| `Incidents` (16) | push per recorded incident and on connect (before `Alerts`); also a request | changed incident (optional), list newest first |
| `HistoryRead` (20) | request | batch of (sensor, oldest, newest, resolution, max points) → (has history, points) each; at most 262,144 points per batch, else `Error` |
| `HistoryRange` (21) | request | sensor → optional (oldest, newest) |
| `ProcessTop` (22), `ProcessHistoryRead` (23) | request | per-process history |
| `ProviderStatuses` (24), `Statistics` (25), `Diagnostics` (26), `ResourceUsage` (27) | request | status and self-accounting |
| `ApplyModules` (28), `ApplySettings` (29) | request | module switches / settings text → result |
| `TerminateProcess` (30), `SetProcessPriority` (31) | request | pid, start time, priority → ok, failure |
| `MarkSlowNow` (32) | request | → optional incident ("that was slow just now"); `Error` (refused) when a read-only client marks too often |
| `Services` (33), `StartupItems` (35), `UserSessions` (36) | request | → optional list (none: the platform cannot list them); `Services` answers `Error` (failed) with the service manager's message when it cannot be queried (`IHelmSession.ServicesUnavailableReason`) |
| `ControlService` (34) | request | name, start flag → ok, failure (refused by a system service, and from clients that are not an elevated administrator or root) |
| `RestartCollector` (37) | request | → ok, failure; the collector then restarts (see Restart) |
| `Connections` (50) | request, slow | → optional sockets (protocol, local and optional remote endpoint, state, pid, optional byte counts) |
| `NetworkActivityInfo` (51) | request | → traffic measured, traffic history tiers |
| `NetworkApps` (52) | request | since → applications (key, name, received and sent bytes or NaN, connections), busiest first |
| `ConnectionLog` (53) | request | since, optional application → remote endpoints with first/last seen and open flag, newest first |
| `NetworkTrafficRead` (54) | request | batch like `HistoryRead`; ids are `rx\|<app>` / `tx\|<app>`; same point limit |
| `Firewall` (55) | request | → optional firewall (name, enabled, can modify for this client, can list blocked, notes) |
| `FirewallRules` (56), `BlockedConnections` (57) | request, slow | – / since → optional list |
| `BlockProgram` (58), `RemoveFirewallRule` (59) | request, slow | program and direction / rule id → ok, failure (authorization as for `ControlService`) |
| `RequestSensor` (40), `ReleaseSensor` (41) | command | token, sensor / token |
| `SetInteractive` (42), `SampleNow` (43), `SetProcessesVisible` (44) | command | flag / – / flag |

Settings travel as the settings file's TOML (`SettingsStore.Format` / `SettingsStore.Parse`) so a new setting needs
no protocol change and the receiver validates it with the same rules as a hand-edited file.

Fields marked "appended" came after the first release of version 1. Readers take them only when bytes remain, so an
older collector and a newer app (or the reverse) still understand each other; a newer request sent to an older
collector is answered with `Error` (unsupported), which the session reports as "not available".

## How it stays cheap and responsive

- **Collector:** the session's events only set a flag; a dispatcher thread encodes each frame once and hands the same
  bytes to every client. Each client has its own writer; frames and process lists are "latest wins", so a client that
  stops reading only skips frames and never slows sampling (`BackpressureTests`: 5000 ticks with a silent client).
  With no client nothing is encoded (no copy of the values, no frame, no process list per tick); process lists are
  only encoded while a client subscribes to them. A client that connects gets the current state encoded then
  (`ServerLimitTests`).
- **Client decoding:** frames are decoded straight into the mirror's values, and a process list reuses the previous
  list's records and strings for processes that did not change (`ProcessListDecoder`), so a steady stream allocates
  little more than the new list's array. `SensorSnapshotStore.Capture` returns one snapshot per frame however often
  `Latest` is read.
- **Budget (spec section 10, self-accounting):** the collector checks its own CPU (average of the last minute) and
  private memory once a minute against `collection.cpu_budget_percent` and `collection.memory_budget_megabytes`
  (`BudgetGovernor`). Two minutes in a row more than 20 % over the CPU budget with no window open double the
  background sampling interval and the background process read interval (sampling at most 60 s, unless the setting is
  longer), and the diagnostics say so ("Collector over its CPU budget (0.24 % > 0.10 %): background sampling slowed
  to 20 s."); ten minutes in a row under 60 % of the budget halve it again. Private memory over its budget is
  reported in the diagnostics; nothing is done about it automatically.
- **Hang detection:** windows are polled every 1 s while a window is open and every 5 s in the background
  (`IncidentRecorderOptions.HangPollInterval`, `BackgroundHangPollInterval`). Windows reports a window as hung only
  after about 5 s without an answer, so faster polling found nothing sooner (it cost 0.37 % of a core at 250 ms).
  Hang durations are lower bounds (first to last poll that saw the window hung, plus the system's detection delay),
  and the incident says so. A collector without a desktop (a Windows service in session 0) does not poll at all.
- **History disk writes:** the bucket each tier is filling stays in a small write-back buffer and is written into
  the memory-mapped file once, when the tier moves on (or on flush), and only entries that changed; in the background
  tiers finer than the sampling interval are not written (at 10 s ticks a 1 s tier holds one bucket in ten, each on
  its own page). Measured before both changes on Linux (96 sensors, defaults, no client): 4.3 KB/s of writes, about
  356 MiB a day, against the spec's 50 MB a day.
- **Slow requests** (`Connections`, `FirewallRules`, `BlockedConnections`, `BlockProgram`, `RemoveFirewallRule`) are
  decoded on the connection's read loop but answered on the thread pool, so a firewall change waiting for an elevation
  prompt does not hold up that client's other requests; their replies may come out of order (clients match the
  correlation id). At most 4 per client run at once; more are answered with `Error` (busy). `RemoteSession` waits up
  to 2 minutes for a firewall change.
- **Network activity:** with `collection.network_activity` (default on) and a platform that lists sockets or
  measures per-process traffic, the session scans on a thread-pool timer every
  `collection.network_activity_interval_milliseconds` in the background (default 30 s; slowed further with the
  budget governor) and every 2 s while a client is interactive (or at the setting when it is shorter). A scan lists
  the sockets, attributes them to applications through the latest process list (unknown pid, or a list older than
  2.5 process reads plus 5 s: `system`, so a reused pid is never put under the application that had it before),
  updates the connection log (remote endpoints only: no listening, loopback or TIME_WAIT sockets) and records each
  application's receive/send rate (from the per-process network rates while the process list is fresh, else from
  per-socket byte counters when the platform has them). When scans are further apart than the finest traffic tier
  (30 s scans, 10 s buckets) the rate is recorded into every bucket since the previous scan (gaps up to three scan
  periods, at least 5 minutes), so totals and graphs cover the whole time. While network activity is on, the
  tracker keeps reading processes in the background (at `collection.background_process_interval_milliseconds`) so the attribution stays
  current. A `Connections` request answers with the latest scan's sockets when that scan is at most 2 s old (the
  Analyze → Network page and the recorder no longer both list every socket every 2 s). The connection log file is
  rewritten within a minute for new, expired or evicted entries and new application names, but only every
  15 minutes when connections merely stayed open (and on exit); entries not seen for longer than the traffic history
  reaches (24 h by default) expire. A listing that failed does not mark the logged connections as closed.
  `RemoteSession` reads traffic through the same tier cache as sensor history (`RemoteHistory` with
  `NetworkTrafficRead`), refreshed after each frame; application lists and logs are cached for a second.
- **Expensive process fields:** fields a platform reads only on demand (`IProcessSourceOptions`, Windows GUI objects:
  an `OpenProcess` per process) are switched on from `display.process_columns` (`gdi-objects`, `user-objects`) only
  while a client shows the process list, and are left out of the snapshot's fields otherwise. Per-process GPU use
  (`IProcessMetricSource` with `Gpu`; on Windows a performance-counter query over every GPU engine instance) is read
  the same way, only while a client shows the process list with a GPU column (`gpu`, `gpu-engine`, `gpu-dedicated`,
  `gpu-shared`; `ProcessTracker.EnabledMetricFields`); the first read after such a pause shows no percent, since a
  rate over the pause would not be current. Per-process network traffic stays on (the network activity needs it).
- **Unknown per-process values:** a metric source that cannot see every process
  (`IProcessMetricSource.AbsentMeansUnknown`: other users' processes, other network namespaces) or that lists a
  process with an unknown GPU percent (NaN: no baseline yet, engines not read) leads to NaN values and, when nothing
  at all is known, the field marked unavailable for that process (`ProcessInfo.Unavailable`), never to 0. The
  process list codec and `RemoteSession` carry NaN and the unavailable fields unchanged.
- **Interactive:** the collector samples fast while any client is interactive (a visible window) and reads processes
  at the fast interval while any client shows them; otherwise it falls back to the slow background intervals. A
  client's sensor requests are released when it disconnects.
- **Client mirrors:** the catalog and latest values are rebuilt locally as real `SensorCatalog`/`SensorSnapshot`
  objects (through a sampler with mirror providers, so ids, roles, components and provider names are identical;
  only the catalog version number is local). Settings, modules, alerts and processes are mirrored from pushes.
  Statuses, statistics, diagnostics and resource usage are cached and refreshed in the background once a second.
- **History:** graphs read history once per pixel column per sample. `RemoteHistory` caches, per sensor, the buckets
  of each tier that a read can still return, fetched in one batch the first time a sensor is read, and assembles
  reads with the store's own tier rules, so they return exactly what the collector's store returns
  (`ServerClientTests.History_reads_match_the_collector_store_exactly` compares 300+ random reads). After each frame
  one batched request fetches the newest bucket(s) of every cached tier, and `SampleArrived` is raised once they are
  in. Sensors not read for 30 s are dropped from the cache.
- **Disconnects:** the session stays usable; values become unavailable (one all-NaN frame), processes empty, the
  collector reads "disconnected", statuses, diagnostics and resource usage of the gone collector are dropped,
  synchronous calls answer at once with nothing, and the session reconnects every 1–5 s, restoring interactive state,
  process visibility and sensor requests (a request released during the restore is released again after it). A
  connection lost while a reconnect is still finishing starts reconnecting again.

## Install (nothing is installed automatically)

Publish first: `pwsh packaging/publish.ps1` (Windows, `win-x64`) or `packaging/publish.sh` (Linux `linux-x64`, macOS
`osx-arm64`; Native AOT cannot cross-compile, a Mac is needed for macOS). Linux binaries can be built from Windows in
Docker (the SDK image needs `clang` and `zlib1g-dev` for Native AOT):

```
docker run --rm -v "$PWD:/src" -w /src mcr.microsoft.com/dotnet/sdk:10.0 bash -c \
  "apt-get update && apt-get install -y clang zlib1g-dev && packaging/publish.sh"
```

| | With session | Always on |
|---|---|---|
| Windows | `packaging\windows\install-session-autostart.ps1` (HKCU Run key, no admin) | `packaging\windows\install-service.ps1` from an elevated PowerShell (`sc.exe create helm-collector`, binary in `%ProgramFiles%\HELM`, LocalSystem or `-Account LocalService`) |
| Linux | `packaging/linux/install.sh session` (systemd user unit `helm-collector.user.service`) | `sudo packaging/linux/install.sh system` (unit `helm-collector.service`, binary in `/opt/helm`, group `helm`, hardened) |
| macOS | `packaging/macos/install.sh session` (LaunchAgent) | `sudo packaging/macos/install.sh system` (LaunchDaemon, binary in `/usr/local/lib/helm`, group `helm`) |

Each has a matching uninstall (`uninstall-*.ps1`, `install.sh remove-session|remove-system`) that keeps history and
settings. Then set the run mode in HELM's settings.

Useful commands: `systemctl --user status helm-collector`, `journalctl --user -u helm-collector`, `sudo systemctl
status helm-collector`, `Get-Service helm-collector`, `launchctl print gui/$(id -u)/de.finalfactory.helm.collector`,
and the log file in the state directory.

## Measured (2026-10-11, Ryzen 9 9950X3D, Windows 11, Native AOT build, no client connected)

Background collector with default settings (slow interval 10 s, per-process history every 30 s, hang detection on),
its own socket, settings and history in a temporary folder, CPU from the process's total processor time:

| | CPU (% of one core) | Private memory | Working set |
|---|---|---|---|
| All modules, minutes 0.5–5.5 | 0.187 % | 33.0 MiB | 68.3 MiB |
| All modules, minutes 5–10 (governor: background sampling slowed to 20 s at minute 3) | 0.120 % | 33.0 MiB | 68.5 MiB |
| Without NVML (`modules.enabled.nvml = false`), minutes 0.5–5.5 | 0.187 % | 18.5 MiB | 51.5 MiB |
| Hang detection off (`diagnosis.tracing = "off"`), minutes 0.5–5.5 | 0.151 % | 32.0 MiB | 65.6 MiB |

Before these changes the review measured 0.52 % of a core (thread cycle counters; hang polling every 250 ms: 0.37 %). Hang polling
every 5 s in the background now costs about 0.04 % (first and last rows). The largest remaining cost is the
background process read for per-process history (~25 ms of CPU per read on Windows with ~750 processes). In each run
the budget governor reported "Collector over its CPU budget … slowed to 20 s" after three minutes and logged it.

Budget: below 0.1 % of one core and below 30 MB. **The collector is still over both on this machine**: CPU settles
at about 0.12 % once the governor has doubled the interval (0.12 % is at the 20 % tolerance, so it does not slow
further), and NVML costs ~14 MiB of private memory that it never returns even after shutdown (the
governor reports the memory but does nothing about it). Without NVML the collector is at 18.5 MiB.

Later the same day (after per-process GPU, network activity and the firewall were added), with other builds running
on the machine, the same background collector measured 0.22–0.39 % of one core over 3 minutes; repeated runs of
one binary differ by about ±0.03 %, so differences below that cannot be told apart this way. Where the time goes
(one variant switched off at a time, governor off with `cpu_budget_percent = 100`, 3 minutes each, run side by
side): sensor sampling at 10 s ≈ 0.11 % (≈ 14 ms of CPU per tick; 60 s ticks: 0.06 % in all), the background
process read with per-process history ≈ 0.10 %, hang polling every 5 s ≈ 0.04 %, network activity ≈ 0.01 %, NVML
≈ 0.01 %, a fixed rest of ≈ 0.04 % (timers and the runtime). Timed per call (thread cycle time, JIT Release, 731
processes): reading every process 42 ms of CPU (0.14 % at one read per 30 s), per-process GPU
(`WindowsGpuProcessSource`) 2.7 ms (7 ms wall), listing the sockets 1.9 ms. Background network scans every 30 s instead of 10 s and per-process
GPU only while a GPU column is shown save about 0.02 % together, below what the 3-minute measurement resolves
(before/after side by side, defaults, governor on: 0.217 / 0.243 % before, 0.252 / 0.234 % after). The
collector stays over its 0.1 % budget; the large costs left are the sensor providers and the process read.

Disk writes (Linux, Docker on the same machine, JIT Release build, defaults, no client, `/proc/<pid>/io`
`write_bytes` over 300 s after one minute): 143,360 bytes, 477 B/s, about 39 MiB a day (before the write-back buffer
and the background tier rule: 4.3 KB/s, about 356 MiB a day). The files are created `0600`.

Linux (Docker, no NVIDIA driver, 96 sensors, 2026-10-10): resident 36.5 MiB, CPU below the 10 ms resolution of
`/proc` over 20 s; .NET's "private memory" on Linux counts reserved virtual memory and is not comparable. SIGTERM
stops it with exit code 0 and removes the socket; the system socket is `srw-rw---- root:helm` in
`drwxr-x--- root:helm /run/helm`.

App in collector mode (a `RemoteSession` that shows ~720 processes, interactive, 60 s): 29 KiB/s of managed
allocations with the decoder reuse, 400 KiB/s with the previous client assemblies against the same collector.
