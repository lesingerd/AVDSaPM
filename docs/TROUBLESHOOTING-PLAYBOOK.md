# Troubleshooting playbook

How to read AVDSaPM's data for the two problems it was built for, plus the usual suspects.

## 1. Intermittent black screen at logon

**Setup:** install the service on the affected hosts (`--install --share …`). Keep
`BlackScreenSeconds` slightly above your normal time-to-desktop (default 60 s).

**When it happens** the service raises *Suspected black screen*, writes
`snapshot-blackscreen-s<id>-HHmmss.txt` and keeps tracing until the shell appears or 5 minutes
pass. Users (or helpdesk in a shadow session) can also press **Mark issue → Black screen**.

**Read the logon trace** (Logons tab or `svc-logon-*.jsonl`, `kind=summary`). The milestones tell
you *where* the logon stopped:

| What the trace shows | Where it is stuck | Look at |
|---|---|---|
| No `userinit.exe start` | Before the shell: profile load, **FSLogix container attach**, Group Policy (computer/user), Winlogon subscribers | FSLogix tab → log errors; snapshot's FSLogix session registry & log tail; event timeline (User Profile 1→2 gap, Winlogon 811/812 pairs, GP 4001/8001); storage probe / SMB latency at that minute |
| `userinit.exe start` but it does not exit, no explorer | Logon scripts / GP scripts (`gpscript.exe`, `cmd.exe`, `powershell.exe` in "new processes") | Shell-Core 9705/9707 (Run keys), GP 5016/7016 extension timings |
| `explorer.exe start` but no `taskbar ready (agent)` | Explorer is hung or crashing: shell extensions, AppReadiness (first logon / Start menu), StartMenuExperienceHost, FSLogix redirections of `AppData\Local\Packages` | AppReadiness/Admin events, Application 1000/1002 for explorer, new-process list (explorer restarted repeatedly?) |
| `rdpinit.exe` present, no `rdpshell.exe` | RemoteApp session initialisation | RdpCoreCDV / RdpCoreTS errors |
| Everything present quickly, user still saw black | Client/graphics side | RemoteFX Graphics *frames skipped* counters, RDP RTT, client build in Sessions tab, Dwm-Core events |

**FSLogix-specific signals**

* `[ERROR` lines in `Profile-*.log` at the logon minute (shown in FSLogix → Log errors, and in the
  evidence file) — e.g. VHD locked by another host (LockedRetryCount × LockedRetryInterval of
  black screen), access denied, disk full, SMB path not found.
* *Locked VHD retry window* check: the maximum black screen a locked container can cause.
* Storage reachability: TCP 445 connect time and path check; SMB Client Shares latency; SMB client
  Connectivity events (reconnects) — Azure Files throttling shows as latency + credit stalls.
* Defender exclusions for `.vhd(x)` (check needs the service / admin).

## 2. Performance degrades over hours/days until the VM is unresponsive

Leave the tray agent (or service) running. The **Leaks & Trends** tab and the `trends` stream
answer "what is growing, how fast, and when will it run out":

| Resource | Symptom when exhausted | Where to look |
|---|---|---|
| **Commit charge** | Apps crash/fail to start, Resource-Exhaustion-Detector 2004, then paging storm | Commit card (time to full); leak suspects by `privateMB`; 2004 events list the top consumers |
| **Paged / nonpaged pool** | System-wide slowness, failures in drivers, eventual hang | Pool tags: fastest-growing tag (Δ). Map tags with `findstr /m /l <tag> C:\Windows\System32\drivers\*.sys`. FSLogix tags start with `frx`/`Frx` |
| **Handles** (process or system) | Slowness, failures in that process | Leak suspects by `handles`; Processes tab sorted by handles |
| **GDI / USER objects** (10 000 per process) | That app stops drawing / creating windows | Alerts *near the 10 000 per-process limit*; Processes tab GDI/USER columns |
| **Global / user atom table** (16 384 each, per session) | New windows/menus/clipboard formats fail across the whole session; stays "dodgy" until reboot | Atoms tab: the top pattern with a huge count is the leaking app (e.g. a framework that registers a unique window message or class name per instance). Atom dumps are written automatically above `AtomCritPct` |
| **Ephemeral TCP ports / CLOSE_WAIT** | Network calls fail intermittently | TCP card; `tcp` stream top owners |
| **Threads** | Scheduler overhead, memory | Leak suspects by `threads` |

Atom table notes:

* Each user session has its **own** global and user atom tables; the agent measures the session it
  runs in, so each user's tray instance reports its own.
* The tool itself creates no atoms while monitoring. If a table is exhausted the agent keeps
  collecting headless and retries its UI with back-off; after three failed UI starts it relaunches
  itself as a fresh process, and the service keeps relaunching it (headless if needed). The
  `ui-failure` stream records atom counts at each failure.
* Once exhausted, the session's atom table is not reliably cleaned up until the session (often the
  VM) restarts. Record the culprit from the dump, then reboot.

## 3. Other usual suspects

| Symptom | Data |
|---|---|
| VM "froze" for seconds | Azure scheduled events (`Freeze`), Kernel-Power / disk 129/153 events, disk latency spikes |
| Slow typing / laggy screen | User input delay (per session and per process), RDP RTT, frames skipped (client/network/server resources) |
| Disconnects | LSM 24/25, RCM events, RdpCoreCDV errors, client build |
| AVD agent unhealthy | AVD & Azure tab: RDInfraAgent registry (IsRegistered, health check report), RDAgentBootLoader service state, WVD-Agent events |
