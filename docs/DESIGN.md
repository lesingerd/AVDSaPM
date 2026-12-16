# AVDSaPM — AVD Stability and Performance Monitor: Design & Intent

## 1. Purpose

AVDSaPM is a single, dependency-free Windows executable that runs **inside an Azure Virtual
Desktop (AVD) session host** and gathers everything the machine itself can tell us about AVD,
FSLogix and general system health — **without az cli, Azure credentials or internet access**.

It is built to chase two specific problem classes, while staying a general diagnostic tool:

| # | Problem | What the tool does about it |
|---|---------|-----------------------------|
| 1 | **Intermittent black screen at logon** (suspected FSLogix) | A Windows service watches every session logon from the first moment (before the user's profile, explorer or the tray exists), traces the logon at 1 s resolution, records milestones (userinit, explorer, sihost, FSLogix attach), raises a *suspected black screen* flag when the shell does not appear in time, and captures an extended evidence bundle (processes, events, FSLogix log/registry state, storage latency). |
| 2 | **Performance degrades over time until the VM is unresponsive** | Long-running sampling of commit charge, kernel pools, handles, per-process private bytes / handles / GDI / USER objects, **global and user atom tables**, TCP port usage, disk / SMB latency. Trend analysis flags leaking processes and projects *time to exhaustion* for commit, pool, atoms and ports. |

## 2. Constraints that drive the design

* **Runs on locked-down session hosts in another domain.** One self-contained `.exe` targeting
  .NET Framework 4.7.2 (in-box on Windows 10/11 multi-session and Server 2019+). No NuGet
  runtime packages, no installer framework, no PowerShell modules, no az cli.
* **Must survive the conditions it is diagnosing.** Low memory, a failing/full disk, a hung WMI,
  a stalled SMB share and an unresponsive shell must not stop data collection or lose data
  already collected.
* **Long unattended runtime.** It may sit in the tray for weeks before an incident. The tool
  itself must not leak, and must restart itself if it ever does.
* **Public repository.** No customer/private data is committed. Screenshots are taken with the
  built-in redaction mode.

## 3. Components

```
                 ┌─────────────────────────── session host ────────────────────────────┐
                 │                                                                     │
  boot ─────────►│  AVDSaPM service (LocalSystem, session 0)                           │
                 │   • system-wide collectors (perf, processes, pools, disks, SMB,     │
                 │     RemoteFX, input delay, events, FSLogix, AVD agent, IMDS)        │
                 │   • session change notifications ─► LogonTracer (1 s sampling)      │
                 │   • launches / supervises one agent per user session ───────┐      │
                 │                                                              ▼      │
  user logon ───►│  AVDSaPM agent (user context, in the user's session)  [tray UI]    │
                 │   • atom tables (only visible from inside the session)              │
                 │   • shell/desktop readiness (Shell_TrayWnd present?)                │
                 │   • GUI: live dashboard, close-to-tray, "Mark issue", snapshot      │
                 │                                                                     │
                 │  DataStore ──► local disk ─(fail)─► alternate disk ─(fail)─► memory │
                 │            └─► network share mirror (if configured)                 │
                 └─────────────────────────────────────────────────────────────────────┘
```

Both roles are the same `AVDSaPM.exe`, selected by command line:

| Command line | Role |
|---|---|
| `AVDSaPM.exe` | Tray/agent mode for the current user session (portable, no admin needed). |
| `AVDSaPM.exe --share \\srv\share\avd` | As above, and saves the share path to `AVDSaPM.ini` next to the exe. |
| `AVDSaPM.exe --install [--share …]` | (Admin) Copies itself to `%ProgramFiles%\AVDSaPM`, registers the service with automatic start and restart-on-failure, starts it. |
| `AVDSaPM.exe --uninstall` | (Admin) Stops and removes the service and the agent autostart. |
| `AVDSaPM.exe --service` | Entry point used by the Service Control Manager. |
| `AVDSaPM.exe --console` | Runs the service engine in a console window (debugging / no-install use). |
| `AVDSaPM.exe --snapshot [dir]` | Writes one complete diagnostic snapshot and exits (use when an issue is noticed). |
| `AVDSaPM.exe --agent` | Agent started by the service in a user session (tray icon by default). |

### Why a service is needed for the black-screen case
`HKLM\…\Run` entries and Startup folder items are processed **by explorer.exe**. In a black-screen
logon explorer often never starts, so a tray-only tool would never run. The service receives
`SessionLogon` from the SCM *before* the shell exists, can see every process in every session,
and can launch the agent directly with `CreateProcessAsUser` (no explorer dependency).

### Why an in-session agent is needed for the atom case
The global atom table belongs to the window station, and the user (RegisterWindowMessage /
RegisterClipboardFormat / RegisterClass) atom table belongs to the session. Neither is visible
from session 0, so atom counting runs in the agent inside each user session.

## 4. Data collected

| Area | Source (all local) | Default cadence |
|---|---|---|
| CPU, memory, commit, kernel pools, handles/threads/processes | `GetSystemTimes`, `GlobalMemoryStatusEx`, `GetPerformanceInfo` | 5 s |
| Per-process CPU, private bytes, working set, handles, threads, I/O, session | `NtQuerySystemInformation(SystemProcessInformation)` (one call, no per-process open) | 5 s |
| Per-process GDI / USER objects | `GetGuiResources` | 30 s |
| Per-session aggregates | derived | 5 s |
| WTS sessions: user, state, client name/IP/build/resolution, connect/logon/idle times | `WTSQuerySessionInformation` (WTSSessionInfo, WTSClientInfo, …) | 15 s |
| RDP transport: TCP/UDP RTT, bandwidth, loss; graphics frames skipped; encoding time | Perf counters *RemoteFX Network*, *RemoteFX Graphics* | 15 s |
| User input delay (per session / per process) | Perf counters *User Input Delay per Session/Process* | 15 s |
| Disk latency & queue, free space | Perf counters *PhysicalDisk*, *LogicalDisk* | 15 s |
| SMB client (Azure Files / FSLogix storage) latency, queue, credit stalls | Perf counters *SMB Client Shares* | 15 s |
| Global & user atom tables: used / 16384, growth, top name patterns | `GlobalGetAtomName`, `GetClipboardFormatName` over 0xC000–0xFFFF | 30 s (agent) |
| TCP connections by state and owning process; ephemeral port use | `GetExtendedTcpTable` | 30 s |
| Kernel pool tags (top paged / nonpaged) | `NtQuerySystemInformation(SystemPoolTagInformation)` | 60 s (service) |
| Services relevant to AVD / FSLogix / logon (state, PID, start type) | `EnumServicesStatusEx` | 60 s |
| FSLogix: version, configuration (secrets redacted), per-session state, profile log errors, VHD location reachability & TCP 445 latency | Registry `HKLM\SOFTWARE\FSLogix`, policies, `%ProgramData%\FSLogix\Logs`, TCP connect | 60 s |
| AVD agent / boot loader / SxS stack / Geneva: versions, registration state (tokens never read) | Registry `HKLM\SOFTWARE\Microsoft\RDInfraAgent`, `RDAgentBootLoader`, `RDMonitoringAgent`, uninstall keys | 10 min |
| **Hosting platform**: Azure VM vs **Azure Local** VM vs other hypervisor / physical, with evidence; Hyper-V physical host (live-migration detection) | SMBIOS (`GetSystemFirmwareTable`, Azure asset tag), Hyper-V KVP registry, `WindowsAzureGuestAgent` / `mocguestagent` / `himds` services, Arc `agentconfig.json`, TCP connect to IMDS / WireServer / HIMDS | 2 min |
| Azure VM: size, region, vmId, image, zone; **scheduled maintenance events (freeze/reboot/redeploy)** — skipped as *not applicable* when the platform is not Azure | Instance Metadata Service `169.254.169.254` (link-local, no internet, no credentials) | 10 min / 60 s |
| Azure Local: Arc machine metadata (resource id, location, tags) | Arc Hybrid Instance Metadata Service `localhost:40342` (Connected Machine agent, no token needed) | 60 min |
| AVD control-plane reachability: DNS + TCP connect to the broker / diagnostics URIs the AVD agent stores in its registry, and Entra ID sign-in | `Dns`, `TcpClient` with 5 s timeouts | 60 s |
| Event logs: TerminalServices LSM/RCM, User Profile Service, Winlogon, GroupPolicy, Shell-Core, AppReadiness, FSLogix, Resource-Exhaustion-Detector, disk/storvsc/NTFS, Application Error/Hang, Kernel-Power | `EventLogReader` with incremental bookmarks | 30 s |
| Configuration limits relevant to leaks | Desktop heap `SharedSection`, `GDIProcessHandleQuota`, `USERProcessHandleQuota`, ephemeral port range, page file | snapshot |
| Self-health: own memory, handles, collector timings/errors/timeouts, sink health | in-process | 60 s |

### 4.1 Azure vs Azure Local

AVD host pools can live on Azure or on **Azure Local** (on-premises Hyper-V clusters managed
through Azure Arc). On Azure Local the Azure-only link-local services (IMDS, Scheduled Events,
WireServer) do not exist and the hypervisor is local, so "IMDS unreachable" is not a fault, VM
pauses come from live migration / cluster-aware updating instead of Scheduled Events, and AVD
control-plane and Azure Files traffic crosses the on-premises network. The `platform` collector
runs first, classifies the host from local evidence only (asset tag, KVP, guest / Arc agents,
link-local reachability, multi-session edition) and every other component reads that result:
the Azure collector skips IMDS and uses Arc HIMDS instead, the UI and snapshots show the platform
and the physical node, alerts cover the Arc / guest agents and host changes, and AVD connectivity
probes report the on-premises path. `Platform=` in the ini overrides detection.

## 5. Analysis

* **Leak detector** — keeps a 60-minute, 1-per-minute history for every process (keyed by PID +
  create time) and fits a least-squares line to private bytes, handles, GDI and USER counts.
  Flags processes with strong, sustained growth (slope over threshold *and* R² ≥ 0.8 *and* ≥ 15
  minutes of data). The same is done for system commit, paged pool, nonpaged pool, atom tables
  and TCP connections, and a **time-to-exhaustion** projection is produced.
* **Alert engine** — threshold rules (commit %, available MB, pool growth, atom %, GDI/USER near
  10 000 per-process quota, disk latency, SMB latency, RDP RTT, input delay, collector timeouts,
  Azure scheduled events). Alerts are de-duplicated and rate-limited, written to the event stream,
  shown in the UI and (optionally) as tray balloon notifications.
* **Logon tracer** (service) — on `SessionLogon`/`RemoteConnect` samples the session's process
  tree every second for `LogonTraceSeconds` (default 300). Records milestones: first seen of
  `winlogon`, `LogonUI`, `userinit`, `explorer`, `sihost`, `ShellExperienceHost`,
  `StartMenuExperienceHost`, `rdpclip`, `rdpinit/rdpshell` (RemoteApp), exit of `userinit`, and
  the agent's "taskbar present" report. If the shell is not ready after `BlackScreenSeconds`
  (default 60) it raises **SuspectedBlackScreen** and captures an evidence bundle: full process
  table of the session, FSLogix session registry + recent profile log lines, the last 15 minutes
  of all logon-related event logs, service states, disk/SMB latency.
* **Logon timeline** (agent and UI) — reconstructs past logons from event logs
  (LSM 21/22/25, RCM 1149, User Profile 1/2, Winlogon 811/812 and 1/2, GroupPolicy 4001/8001,
  Shell-Core 9705/9706, FSLogix) so a logon that eventually recovered can still be measured.

## 6. Storage & durability

All output is **JSON Lines** (one self-contained JSON object per line; a torn final line never
corrupts earlier data). Layout:

```
<root>\<HOST>\<yyyy-MM-dd>\<role>-<stream>-<HH>.jsonl
    role   = svc | s<sessionId>  (agent)
    stream = system | process | session | rdp | disk | atoms | net | fslogix | avd | events |
             alerts | logon | markers | health | snapshot
```

Sinks are evaluated independently:

1. **Primary local** — first writable of: `DataRoot` from config, `%ProgramData%\AVDSaPM\data`,
   `<exe folder>\data`, any other fixed disk (e.g. the Azure temporary `D:` disk),
   `%TEMP%\AVDSaPM`. The profile-backed `%TEMP%` is deliberately last because FSLogix may be the
   thing that is failing.
2. **Share mirror** — `SharePath` (UNC) if configured; every record is written there too.

Each sink has its own writer thread and bounded queue. A write that does not complete within
`WriteTimeoutSeconds` marks the sink *stalled*; it is retried with back-off, and the primary chain
fails over to the next candidate. If **every** sink is unavailable, records are kept in a bounded
in-memory buffer and flushed, oldest first, when any sink recovers. Disk free space is checked
before writing (`MinFreeMB`). Files are opened, appended and closed per batch (no long-held
handles), flushed to disk, and pruned by age (`RetentionDays`) and total size (`MaxLocalMB`).

Network access identity: the agent writes as the signed-in user; the service writes as the
**computer account** (`DOMAIN\HOST$`). The share must allow both (e.g. *Domain Computers* and
*Domain Users*: create files/folders, write, no delete needed).

## 7. Hardening for long runtime

* Every collector runs on the scheduler with an individual timeout; a hung collector is reported,
  its next runs are skipped until it returns, and other collectors are unaffected. WMI is avoided
  in recurring paths (it is a common hang point on a struggling VM).
* Unhandled exception handlers on all threads; exceptions are logged and the component continues.
* A 4 MB emergency memory reserve is released on `OutOfMemoryException` so the failure can be
  recorded.
* Bounded memory everywhere: ring buffers for history, capped queues, capped per-process tracking
  (dead processes are evicted).
* Self-monitor: if own private bytes, handles or GDI objects exceed limits, the process records
  why and restarts itself (service: exits non-zero so SCM restarts it; agent: relaunches then exits).
* Service registered with SCM failure actions *restart / restart / restart* and automatic start.
* The service relaunches a session's agent if it dies, unless the user chose **Exit** from the
  tray (honoured for that logon only).
* Process priority *AboveNormal* by default (configurable) so data is still recorded when the VM
  is near saturation; the tool's own overhead is small (typically < 1 % CPU, < 80 MB).

### 7.1 Surviving atom-table exhaustion

When the user or global atom table is (or was recently) full, anything that registers a window
class or window message fails — including WinForms itself, which registers per-process window
classes (`WindowsForms10.*`) and messages. After the table recovers the session stays "dodgy"
until reboot, but most fresh process launches succeed. The tool therefore:

1. **Separates collection from UI.** The collection engine, storage and atom monitor create no
   windows and register no atoms. The engine starts first and keeps running regardless of the UI.
2. **Runs the UI on its own STA thread.** If creating the tray icon or form throws (typically
   `Win32Exception`/`OutOfMemoryException`/"Not enough storage"/"Invalid window class"), the UI
   thread ends, the failure is recorded (`ui-failure` event with current atom counts), and the
   engine carries on *headless*.
3. **Retries the UI with back-off** (15 s → 30 s → 60 s … capped at 5 min, forever). After every
   3rd failure the WinForms state in this process is considered poisoned, so the agent
   **relaunches itself as a fresh process** (the new instance takes over the single-instance mutex
   and data streams; the old instance exits only after the new one reports healthy). If the main
   window was open it is reopened after a rebuild or relaunch (`--show`). A UI that ran for 30
   minutes before failing starts the count again.
4. **Treats errors in a running UI the same way.** A session that recovered from a full atom table
   stays unstable: windows that exist keep failing in odd places (null references, "Error creating
   window handle", "Not enough memory resources"), and opening the window sometimes fails and then
   works on the next try. So:
   * every refresh, button, menu item and selection handler runs inside `Ui.Guard`, which logs and
     counts the error instead of letting it reach WinForms;
   * WinForms' modal "unhandled exception" dialog is never used — it would block the UI thread
     until someone clicks it. The thread's exception handler only counts;
   * 10 UI errors within a minute, or a main window that cannot be created, **rebuild the UI**: the
     exit is *posted* to the message loop (exiting inside an error handler drops the handler while
     WinForms is still dispatching queued callbacks, and the next error would get the default
     dialog), then the normal retry / relaunch path above runs;
   * the tray context cleans up after a failed start, and each "show window" request is delivered
     to every listener separately, so a listener left behind by a dead UI thread cannot block the
     live one.
5. **Service supervision.** The service relaunches a missing/crashed agent with exponential
   back-off (30 s → 10 min cap, never gives up while the session exists) and launches it in
   `--headless` mode after repeated UI failures, so atom/session data keeps flowing even when no
   window can be created.
6. **Captures the culprit.** When either atom table passes 80 % the agent writes a full dump of
   atom names grouped by pattern (once per 15 min while high), so the leaking application can be
   identified from the data even if the session later becomes unusable.

## 8. Privacy

* Secrets are never read or are redacted at source: `RegistrationToken`, `*Key*`, `*Secret*`,
  `*Password*`, connection-string `AccountKey=`/`SharedAccessSignature=`/`sig=` values.
* No screen capture, no keystroke data, no file contents other than FSLogix log lines.
* **Redact mode** (`--redact` or View ▸ Redact) masks host, user, domain names, SIDs, IP
  addresses, GUIDs and UNC servers in the UI. All screenshots in `docs/screenshots` are produced
  with it.

## 9. Configuration (`AVDSaPM.ini`, next to the exe)

See [USAGE.md](USAGE.md#configuration) for every key. The file is plain `key=value`, so it can be
dropped next to the exe by any deployment method.

## 10. Non-goals

* No remediation (it never kills processes, logs users off or changes FSLogix settings).
* No cloud upload; the share mirror is the only off-box path.
* No dependency on Azure Monitor / Log Analytics, though the JSONL output can be ingested there.
