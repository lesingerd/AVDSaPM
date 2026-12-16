# AVDSaPM — Usage

## Requirements

* Windows 10/11 multi-session, Windows Server 2019 or later (any AVD session host).
* .NET Framework 4.7.2+ (in-box on all of the above). No other dependencies.
* x64 (AnyCPU build; runs natively on ARM64 with .NET Framework 4.8.1).

## Quick start

### A. "Something is wrong right now" (no install, no admin)

1. Copy `AVDSaPM.exe` anywhere on the session host (e.g. a share or the desktop) and run it.
2. The dashboard opens. Closing it keeps it running in the notification area (tray).
3. Use **Mark issue…** when the problem happens: it records a timestamped marker and captures a
   full snapshot (plus an atom-table dump) to every data location.

Without the service the tool still sees: all processes in all sessions (CPU, memory, handles),
system memory/commit/pools/pool tags, disk/SMB/RDP counters, sessions, events, FSLogix
config/logs, Azure metadata, and the **atom tables of your own session**. GDI/USER counts are
only available for your own processes.

### B. Catching intermittent black screens / slow degradation (recommended)

From an elevated prompt on each session host (or via your deployment tool):

```
AVDSaPM.exe --install --share \\fileserver\diag$\avdsapm
```

This:

* copies the exe to `%ProgramFiles%\AVDSaPM\` and writes `SharePath` into `AVDSaPM.ini` there,
* registers the **AVDSaPM** service (automatic start, LocalSystem, restart on failure ×3),
* grants *Users* modify on `%ProgramData%\AVDSaPM` (shared data/state for session agents),
* starts the service.

The service then traces every logon at 1 s resolution and starts an agent (tray icon) in every
user session **after** `userinit.exe` starts — i.e. after the profile / FSLogix container is
attached, so it never interferes with profile loading.

Remove with `AVDSaPM.exe --uninstall` (data is left in place).

### C. One-shot collection

```
AVDSaPM.exe --snapshot C:\Temp
```

Collects for up to 60 s and writes `snapshot-cli-HHmmss.txt` to `C:\Temp` and to the data
locations, plus an atom dump when run inside a user session.

## Command line

| Option | Meaning |
|---|---|
| *(none)* | Tray agent for this session, window shown. |
| `--minimized` | Start in the tray without opening the window. |
| `--headless` | Collect only, no tray icon / window (used automatically after repeated UI failures). |
| `--share <UNC>` | Mirror all data to this share and save it in `AVDSaPM.ini` next to the exe. |
| `--install [--share <UNC>]` | Install / update the service (admin). Re-running updates the installed exe. |
| `--uninstall` | Stop and delete the service, stop agents (admin). |
| `--console` | Run the service engine in a console (prints a status line every 30 s; Ctrl+C stops). |
| `--snapshot [folder]` | One complete snapshot, then exit. |
| `--redact` | Mask host/user/domain/client names, SIDs, IPs, GUIDs, UNC servers in the UI. |
| `--verbose` | Debug-level internal log. |
| `--agent` | (internal) agent started by the service. |
| `--takeover <pid>` / `--ui-failures <n>` | (internal) self-relaunch hand-over. |
| `--simulate-ui-failures <n>` | (test) make the first *n* UI starts fail as if the atom table were full. |
| `--screenshots <folder> [--wait s]` | (docs) render every tab, redacted, to PNG. |

## The window

| Tab | What it shows |
|---|---|
| **Overview** | Task-Manager-style cards with 60-minute sparklines: CPU, available memory, commit (+ time to full), paged/nonpaged pool, handles, global & user atoms, disk/SMB/storage latency, RDP RTT, input delay, TCP ports, sessions, FSLogix health; and all active alerts. |
| **Processes** | Every process in every session: CPU, private bytes, working set, handles, threads, GDI, USER, I/O, start time, hosted services. Filter / this-session-only. |
| **Sessions & RDP** | WTS sessions (client name/IP/build/resolution, logon, idle) with per-session totals; RemoteFX network/graphics and input-delay counters. |
| **Leaks & Trends** | Processes with sustained growth, system trends with time-to-exhaustion, kernel pool tags (top and fastest-growing). |
| **Atoms** | Global and user atom table usage with history and the top name patterns (the leaking app's atoms group together). |
| **FSLogix** | Health checks, per-session registry state, effective configuration (secrets removed), storage reachability, log errors/warnings, log tail. |
| **Logons** | Service traces (milestones, flags, evidence file) and a logon timeline rebuilt from event logs for any logon in the last 3 days. |
| **Events** | All collected events from ~30 logs, filterable. |
| **AVD & Azure** | OS, Azure VM metadata (size, image, host pool tags), scheduled maintenance events, AVD agent / boot loader registry, RDS config, limits, AVD-relevant software, relevant services. |
| **Counters** | Every performance counter value collected. |
| **Monitor health** | Data sinks (where data goes, queue, errors), collector timings/failures/hangs, effective config, internal log. |

Toolbar: **Mark issue…**, **Capture snapshot**, **Atom dump**, **Open data folder**, **Settings
file**, **Redact**. Tray menu: Open, Mark issue now…, Capture snapshot, Exit.

The tray icon carries a status dot: green (no alerts), amber (warning), red (critical). Critical
alerts also raise a balloon notification (at most every 2 minutes; `Balloons=false` disables).

## Configuration

`AVDSaPM.ini` next to the exe (a copy in `%ProgramData%\AVDSaPM\` is also read; the exe folder
wins). Plain `key=value`. Every key is optional.

| Key | Default | Meaning |
|---|---|---|
| `SharePath` | *(empty)* | UNC path that receives a copy of every record. |
| `DataRoot` | *(empty)* | Preferred local folder (default `%ProgramData%\AVDSaPM\data`). |
| `SampleSeconds` | 5 | System and process sampling. |
| `CounterSeconds` | 15 | Performance counters. |
| `AtomSeconds` | 30 | Atom table scan (agent). |
| `EventSeconds` | 30 | Event log polling. |
| `SlowSeconds` | 60 | Services, FSLogix, storage probes, pool tags. |
| `ProcessTopN` | 15 | Processes written per category (CPU, private, handles, GDI, USER, I/O). |
| `ProcessWriteSeconds` | 30 | Interval for the top-N process record. |
| `FullProcessListMinutes` | 15 | Interval for the complete process list. |
| `RetentionDays` | 14 | Local retention. |
| `MaxLocalMB` | 2048 | Local size cap (oldest first; files modified in the last 2 h are never pruned). |
| `ShareRetentionDays` | 30 | Prune this host's share folder (0 = never). |
| `MinFreeMB` | 200 | Skip a disk/share with less free space. |
| `WriteTimeoutSeconds` | 10 | A write slower than this marks the location stalled → fail-over. |
| `LogonTraceSeconds` | 300 | Length of each logon trace. |
| `BlackScreenSeconds` | 60 | Shell not ready after this ⇒ suspected black screen + evidence capture. |
| `SessionAgent` | Tray | Service launches `Tray`, `Headless` or `Off` agents. |
| `ProcessPriority` | AboveNormal | `Normal`, `AboveNormal`, `High`. |
| `ImdsEnabled` | true | Query the Azure Instance Metadata Service. |
| `Balloons` | true | Balloon notifications for critical alerts. |
| `AtomWarnPct` / `AtomCritPct` | 60 / 80 | Atom alert thresholds (critical also writes a full atom dump, max every 15 min). |
| `CommitWarnPct` / `CommitCritPct` | 85 / 95 | Commit charge thresholds. |
| `AvailableMBWarn` | 1024 | Available physical memory warning. |
| `DiskLatencyWarnMs` | 50 | Disk latency warning (critical = 4×). |
| `SmbLatencyWarnMs` | 50 | SMB share latency warning (critical = 4×). |
| `RdpRttWarnMs` | 150 | RDP RTT warning (critical = 2.5×). |
| `InputDelayWarnMs` | 500 | Input delay warning (critical = 4×). |
| `SelfMaxPrivateMB` / `SelfMaxHandles` | 600 / 8000 | Self-restart thresholds for AVDSaPM itself. |
| `Redact` | false | Start the UI with redaction on. |

### Share permissions

* Agents write as the signed-in **user**; the service writes as the **computer account**
  (`DOMAIN\HOST$`). Grant e.g. *Domain Users* and *Domain Computers* "Create files / write data,
  Create folders / append data" on the share folder. Delete is not required.
* Data lands in `<share>\<HOST>\<yyyy-MM-dd>\`.

## Where data goes

See [DATA-FORMAT.md](DATA-FORMAT.md). In short: `<root>\<HOST>\<date>\<role>-<stream>-<HH>.jsonl`
plus text reports (`snapshot-*.txt`, `snapshot-blackscreen-*.txt`, `atoms-dump-*.txt`). Roots, in order:
`DataRoot`, `%ProgramData%\AVDSaPM\data`, `<exe>\data`, other fixed disks (`D:\AVDSaPM\data` …),
`%TEMP%\AVDSaPM\data`; plus the share mirror.
