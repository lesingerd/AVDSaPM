# AVDSaPM — Data format

All recurring data is **JSON Lines**: one JSON object per line, UTF-8, CRLF. Each line is
independent, so a file cut short by a crash or a lost share is still readable up to the last
complete line.

```
<root>\<HOST>\<yyyy-MM-dd>\<role>-<stream>-<HH>.jsonl
<root>\<HOST>\<yyyy-MM-dd>\snapshot-<reason>-<HHmmss>.txt      human-readable reports
<root>\<HOST>\<yyyy-MM-dd>\atoms-dump-<role>-<HHmmss>.txt      full atom name lists
```

`role` is `svc` (service), `s<session>-<user>` (agent), `con-s<session>-<user>` (console),
`snap` (snapshot run).

Every record starts with the same envelope:

```json
{"ts":"2026-12-16T13:28:34.7475141-08:00","host":"HOST01","role":"svc","stream":"system", ...}
```

## Streams

| Stream | Written by | Cadence | Content |
|---|---|---|---|
| `lifecycle` | all | events | start/stop, agent launches, relaunch, self-restart, user exit |
| `system` | owner¹ | 5 s | cpu, kernelCpu, memLoad, physMB, availMB, commitMB/LimitMB/PeakMB/Pct, pagedMB, nonPagedMB, cacheMB, handles, threads, processes, uptimeH |
| `process` | owner | 30 s top-N / 15 min full | `kind` top/full; `procs[]`: pid, ppid, name, sid, cpu, privMB, wsMB, handles, threads, gdi, user, rdKBs, wrKBs, start, svc |
| `session-agg` | owner | 30 s | per session: procs, cpu, privMB, wsMB, handles, threads, gdi, user |
| `session` | owner | on change / 5 min | WTS sessions: id, state, user, client, clientIp, clientBuild, display, logon, connect, disconnect, lastInput |
| `counters` | owner | 15 s | `{category:{instance:{counter:value}}}` (single-instance categories use `_`) |
| `tcp` | owner | 30 s | totals by state, ephemeral ports in use / capacity, top owning processes |
| `services` | owner | on change | relevant services/drivers: name, state, start type, pid, exit code |
| `fslogix` | owner | on change / 60 min | `kind` config (effective registry, checks) or sessions (per-SID registry state) |
| `fslogix-log` | owner | as written | FSLogix log lines containing ERROR or WARN: `area`, `file`, `line`, plus `level`, `code`, `pattern` (message with numbers / paths / SIDs replaced, the grouping key) and `assessment` (Unknown / Benign / Notable / Critical) |
| `storage-probe` | owner | 60 s | per target: `kind` storage (FSLogix / data share) or avd (AVD control plane, Entra ID), DNS ms, TCP connect ms, path check ms / result |
| `avd` | owner | 10 min | OS build, AVD agent / boot loader / monitoring registry, RDS config, limits, software |
| `platform` | owner | on change | `kind` detected: platform (AzureVm / AzureLocal / HyperVOnPrem / OtherVirtual / Physical), confidence, hypervisor, firmware, physicalHost, IMDS / WireServer / HIMDS reachability, guest / Arc agent states, Arc config, evidence, notes; `kind` host-change: from / to (live migration) |
| `azure` | owner | 60 min / on change | `kind` instance (Azure IMDS), arc-instance (Arc HIMDS on Azure Local) or scheduledEvents |
| `events` | owner | 30 s | time, channel, provider, id, level, record, msg |
| `pooltags` | service/console | 60 s | top paged, top nonpaged, top growth (Δ over ~60 min) |
| `trends` | owner | 60 s | leak suspects and system trends with hoursToLimit |
| `alerts` | all | on change | raised / escalated / ongoing (15 min) / cleared, with key, severity, category, message |
| `atoms` | agent | 30 s | global, user, %; top patterns every 10 min or whenever above warning |
| `shell` | agent | 10 s for 10 min, then on hung windows | taskbar present, explorer pid, hung windows; `taskbar-ready` event with seconds since logon |
| `logon` | service | 1 s during a trace | `kind` start / sample / summary (milestones, flags, blackScreen, evidence) |
| `wts` | service | events | raw SCM session-change notifications (logon, logoff, connect, lock …) |
| `markers` | agent | user action | Mark issue: kind + note |
| `snapshot` | all | user / black screen | pointer to the snapshot text file |
| `ui-failure` | agent | events | UI could not be created, failed, or was rebuilt after a burst of errors: `failures`, `error`, atom counts at that moment |
| `health` | all | 30 s | AVDSaPM's own memory/handles/GDI, store state, collector statistics |
| `log` | all | as written | internal log (info/warn/error) |

¹ *owner*: the service when it is running; otherwise the agent/console. Agents skip duplicate
system-wide writes while the service heartbeat is fresh, but still collect for their own UI.

## Querying

PowerShell:

```powershell
Get-Content .\HOST01\2026-12-16\svc-system-14.jsonl | ConvertFrom-Json |
  Select-Object ts, cpu, availMB, commitPct, pagedMB, nonPagedMB, handles | Format-Table

# every suspected black screen on all hosts in the share
Get-ChildItem \\srv\diag$\avdsapm\*\*\svc-logon-*.jsonl | Get-Content |
  ConvertFrom-Json | Where-Object { $_.kind -eq 'summary' -and $_.blackScreen }
```

Azure Data Explorer / Log Analytics can ingest the files directly as multi-line JSON.
