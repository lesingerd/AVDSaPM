using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using AVDSaPM.Core;

namespace AVDSaPM.Collectors
{
    /// <summary>
    /// Human-readable diagnostic report of everything currently known. Used for "Capture snapshot",
    /// "Mark issue", --snapshot and the automatic black-screen evidence bundle.
    /// </summary>
    public static class SnapshotBuilder
    {
        public static string Capture(Engine e, int? sessionId, string reason, LogonTrace trace = null)
        {
            var text = Build(e, sessionId, reason, trace);
            string file = $"snapshot-{Safe(reason)}-{DateTime.Now:HHmmss}.txt";
            e.Store.WriteFile(file, text);
            e.Store.Write("snapshot", new Rec { { "reason", reason }, { "file", file }, { "session", sessionId }, { "chars", text.Length } });
            Log.Info("snapshot", "written: " + file);
            return file;
        }

        private static string Safe(string s) => new string((s ?? "manual").Select(c => char.IsLetterOrDigit(c) || c == '-' ? c : '_').ToArray());

        public static string Build(Engine e, int? sessionId, string reason, LogonTrace trace = null)
        {
            var st = e.State;
            var sb = new StringBuilder(64 * 1024);
            void h(string title) => sb.AppendLine().AppendLine(new string('=', 100)).AppendLine("  " + title).AppendLine(new string('=', 100));
            string f(double v, string fmt = "0.0") => double.IsNaN(v) ? "-" : v.ToString(fmt, CultureInfo.InvariantCulture);

            sb.AppendLine($"AVDSaPM diagnostic snapshot  {DateTime.Now:yyyy-MM-dd HH:mm:ss zzz}");
            sb.AppendLine($"Host: {Environment.MachineName}   Reason: {reason}   Session filter: {(sessionId?.ToString() ?? "all")}");
            sb.AppendLine($"AVDSaPM {e.Version} role={e.Role} pid={System.Diagnostics.Process.GetCurrentProcess().Id} session={e.SessionId} admin={e.IsAdmin} uptime={(DateTime.UtcNow - e.StartedUtc).TotalMinutes:0} min");
            sb.AppendLine($"OS: {st.Avd?.OsCaption} {st.Avd?.OsBuild}   CLR {Environment.Version}");
            var pl = st.Platform;
            if (pl != null) sb.AppendLine($"Platform: {pl.Label} ({pl.Confidence})" + (pl.PhysicalHost.Length > 0 ? $"   Physical host: {pl.PhysicalHost}" : "") + (pl.HyperVVmName.Length > 0 ? $"   Hyper-V VM: {pl.HyperVVmName}" : ""));

            if (trace != null)
            {
                h("LOGON TRACE");
                sb.AppendLine(trace.Summary);
                foreach (var m in trace.Milestones.OrderBy(x => x.Value)) sb.AppendLine($"  {m.Value,7:0.0}s  {m.Key}");
                foreach (var fl in trace.Flags) sb.AppendLine("  FLAG: " + fl);
                sb.AppendLine("  New processes in session:");
                foreach (var p in trace.NewProcesses.Take(200)) sb.AppendLine("    " + p);
            }

            var s = st.System;
            h("SYSTEM");
            if (s != null)
            {
                sb.AppendLine($"CPU {f(s.CpuPct)}% (kernel {f(s.KernelPct)}%)  cores {s.Cpus}  uptime {f(s.UptimeHours)} h");
                sb.AppendLine($"Memory: {f(s.AvailPhysMB, "0")} MB available of {f(s.TotalPhysMB, "0")} MB (load {s.MemLoad}%)");
                sb.AppendLine($"Commit: {f(s.CommitMB, "0")} / {f(s.CommitLimitMB, "0")} MB ({f(s.CommitPct)}%), peak {f(s.CommitPeakMB, "0")} MB");
                sb.AppendLine($"Kernel pools: paged {f(s.PagedMB, "0")} MB, nonpaged {f(s.NonPagedMB, "0")} MB, cache {f(s.CacheMB, "0")} MB");
                sb.AppendLine($"Handles {s.Handles:N0}  threads {s.Threads:N0}  processes {s.Processes:N0}");
            }

            h("ACTIVE ALERTS");
            foreach (var a in e.Alerts.Active()) sb.AppendLine($"[{a.Severity}] {a.Category}: {a.Message}  (since {a.FirstUtc.ToLocalTime():HH:mm:ss}, x{a.Count})");

            h("SESSIONS");
            foreach (var x in st.Sessions)
                sb.AppendLine($"#{x.SessionId,-3} {x.State,-12} {x.Account,-30} client={x.ClientName} ip={x.ClientAddress} build={x.ClientBuild} display={x.ClientDisplay} logon={x.LogonTime:HH:mm:ss} idle={f(x.IdleMinutes, "0")}m");
            var agg = st.Processes?.Sessions;
            if (agg != null)
                foreach (var a in agg) sb.AppendLine($"  session {a.SessionId}: {a.Processes} procs, CPU {f(a.CpuPct)}%, private {f(a.PrivateMB, "0")} MB, handles {a.Handles:N0}, GDI {a.Gdi:N0}, USER {a.User:N0}");

            var procs = st.Processes?.All ?? new List<ProcInfo>();
            string row(ProcInfo p) => $"{p.Pid,7} {p.SessionId,3} {Trunc(p.Name, 34),-34} {f(p.CpuPct),6} {f(p.PrivateMB, "0"),8} {f(p.WorkingSetMB, "0"),8} {p.Handles,7} {p.Threads,5} {p.Gdi,6} {p.User,6} {p.Started:MM-dd HH:mm:ss} {p.Services}";
            const string hdr = "    PID SES NAME                                 CPU%   PrivMB     WSMB Handles  Thr    GDI   USER Started        Services";
            if (sessionId.HasValue)
            {
                h($"PROCESSES IN SESSION {sessionId}");
                sb.AppendLine(hdr);
                foreach (var p in procs.Where(p => p.SessionId == sessionId).OrderBy(p => p.CreateTime)) sb.AppendLine(row(p));
            }
            h("TOP PROCESSES (CPU / private bytes / handles / GDI / USER)");
            sb.AppendLine(hdr);
            var top = procs.OrderByDescending(p => p.CpuPct).Take(15).Concat(procs.OrderByDescending(p => p.PrivateMB).Take(15))
                .Concat(procs.OrderByDescending(p => p.Handles).Take(10)).Concat(procs.OrderByDescending(p => p.Gdi).Take(10)).Concat(procs.OrderByDescending(p => p.User).Take(10)).Distinct();
            foreach (var p in top) sb.AppendLine(row(p));

            var lk = st.Leaks;
            h("LEAK SUSPECTS & TRENDS");
            if (lk != null)
            {
                foreach (var x in lk.Suspects) sb.AppendLine($"{x.Name} pid {x.Pid} s{x.SessionId} {x.Metric}: {f(x.Start, "0")} -> {f(x.Current, "0")} over {f(x.Minutes, "0")} min (+{f(x.SlopePerHour, "0")}/h, R2 {f(x.R2, "0.00")})");
                foreach (var t in lk.Trends) sb.AppendLine($"{t.Metric}: {f(t.Current, "0")}{t.Unit} slope {f(t.SlopePerHour, "0.0")}/h R2 {f(t.R2, "0.00")} limit {f(t.Limit, "0")} time-to-limit {(double.IsNaN(t.HoursToLimit) ? "-" : f(t.HoursToLimit) + " h")}");
            }

            var at = st.Atoms;
            h("ATOM TABLES" + (at != null ? $" (session {at.SessionId})" : " (not visible from this process - see agent data)"));
            if (at != null)
            {
                sb.AppendLine($"Global {at.Global}/{AtomCollector.Capacity} ({f(at.GlobalPct)}%)   User {at.User}/{AtomCollector.Capacity} ({f(at.UserPct)}%)");
                sb.AppendLine("Global top:"); foreach (var p in at.GlobalTop.Take(15)) sb.AppendLine($"  {p.Count,6} {p.Pattern}   e.g. {p.Example}");
                sb.AppendLine("User top:"); foreach (var p in at.UserTop.Take(15)) sb.AppendLine($"  {p.Count,6} {p.Pattern}   e.g. {p.Example}");
            }

            var c = st.Counters;
            h("PERFORMANCE COUNTERS");
            if (c != null)
            {
                sb.AppendLine($"Disk latency max {f(c.DiskLatencyMaxMs)} ms ({c.DiskLatencyWorst}); SMB max {f(c.SmbLatencyMaxMs)} ms ({c.SmbLatencyWorst}); RDP RTT {f(c.RdpRttMs)} ms; input delay {f(c.InputDelayMaxMs)} ms");
                foreach (var v in c.Values) sb.AppendLine($"  {v.Category} | {v.Instance} | {v.Counter} = {f(v.Value, "0.###")}");
                sb.AppendLine("  read time: " + string.Join(", ", c.CategoryMs.Select(kv => kv.Key + " " + kv.Value.ToString("0") + "ms")));
                if (c.MissingCategories.Count > 0) sb.AppendLine("  (not present: " + string.Join(", ", c.MissingCategories) + ")");
            }

            var tcp = st.Tcp;
            h("TCP");
            if (tcp != null)
            {
                sb.AppendLine($"total {tcp.Total} established {tcp.Established} time_wait {tcp.TimeWait} close_wait {tcp.CloseWait} ephemeral {tcp.Ephemeral}/{tcp.EphemeralCapacity}");
                foreach (var p in tcp.TopProcesses) sb.AppendLine($"  {p.name} ({p.pid}) {p.count} sockets, {p.closeWait} close_wait");
            }

            var fs = st.Fslogix;
            h("FSLOGIX");
            if (fs != null)
            {
                sb.AppendLine($"Installed {fs.Installed} version {fs.Version}  errors last hour {fs.ErrorsLastHour}");
                foreach (var ch in fs.Checks) sb.AppendLine($"  [{ch.Status}] {ch.Name}: {ch.Detail}");
                sb.AppendLine("Configuration:"); foreach (var r in fs.Config) sb.AppendLine($"  {r.Path}\\{r.Name} = {r.Value}");
                sb.AppendLine("Sessions:");
                foreach (var x in fs.Sessions) { sb.AppendLine($"  [{x.Kind}] {x.Sid} {x.User}"); foreach (var v in x.Values) sb.AppendLine($"      {v.Path.Substring(v.Path.LastIndexOf('\\') + 1)}\\{v.Name} = {v.Value}"); }
                sb.AppendLine("Log errors / warnings by message (most significant first):");
                if (fs.LogGroups.Count == 0) sb.AppendLine("  none");
                foreach (var g in fs.LogGroups.OrderByDescending(g => g.Rank).ThenByDescending(g => g.Last ?? DateTime.MinValue).Take(40))
                {
                    sb.AppendLine($"  [{(g.Assessment == FslAssessment.Unknown ? "-" : g.Assessment.ToString().ToLowerInvariant())}] {g.Area} {g.Level} x{g.Count} ({g.CountSinceStart} since start)" +
                        (g.First.HasValue ? $" {g.First:MM-dd HH:mm}..{g.Last:MM-dd HH:mm}" : "") + (g.Code.Length > 0 ? $" code {g.Code}" + (g.CodeText.Length > 0 ? " (" + g.CodeText + ")" : "") : ""));
                    sb.AppendLine("      " + g.Pattern);
                    if (g.Hint.Length > 0) sb.AppendLine("      -> " + g.Hint);
                    var pids = g.Pids.GroupBy(p => p.pid).Reverse().Take(10).Select(p => $"{p.Key}={UI.MainForm.PidName(p.Key, p.Last().at)}").ToList();
                    if (pids.Count > 0) sb.AppendLine("      pids: " + string.Join(", ", pids));
                }
                sb.AppendLine("Recent log problems (raw):"); foreach (var l in fs.RecentProblems.Skip(Math.Max(0, fs.RecentProblems.Count - 80))) sb.AppendLine("  " + l);
                sb.AppendLine("Log tail:"); foreach (var l in fs.Tail.Skip(Math.Max(0, fs.Tail.Count - 200))) sb.AppendLine("  " + l);
            }
            var pr = st.StorageProbes;
            if (pr != null) { sb.AppendLine("Storage probes:"); foreach (var r in pr.Results.Where(x => !x.Target.IsAvd)) sb.AppendLine($"  {r.Target.Source} {r.Target.Host}:{r.Target.Port} -> {r.Summary}"); }

            h("SERVICES (relevant)");
            if (st.Services != null) foreach (var x in st.Services.Relevant.OrderBy(x => x.Name)) sb.AppendLine($"  {x.Name,-34} {x.State,-12} {x.StartType,-15} pid {x.Pid}  {x.Display}");

            h("AVD AGENT / RDS");
            if (st.Avd != null)
            {
                sb.AppendLine($"Registered: {st.Avd.IsRegistered?.ToString() ?? "unknown"}  SxS: {string.Join(", ", st.Avd.SxsStacks)}");
                foreach (var r in st.Avd.Agent.Concat(st.Avd.Rds).Concat(st.Avd.Limits)) sb.AppendLine($"  {r.Path}\\{r.Name} = {r.Value}");
                sb.AppendLine("Software:"); foreach (var x in st.Avd.Software) sb.AppendLine($"  {x.Name} {x.Version} ({x.Publisher}) {x.InstallDate}");
            }
            h("PLATFORM");
            if (pl != null)
            {
                sb.AppendLine($"{pl.Label}  confidence={pl.Confidence}  hypervisor={pl.Hypervisor}  firmware={pl.Manufacturer} / {pl.Product} / {pl.BiosVersion}");
                foreach (var x in pl.Evidence) sb.AppendLine("  evidence: " + x);
                foreach (var kv in pl.Arc) sb.AppendLine($"  arc {kv.Key}: {kv.Value}");
                foreach (var x in pl.Notes) sb.AppendLine("  note: " + x);
            }
            var avdProbes = st.StorageProbes?.Results.Where(r => r.Target.IsAvd).ToList();
            if (avdProbes != null && avdProbes.Count > 0)
            {
                sb.AppendLine("AVD connectivity:");
                foreach (var r in avdProbes) sb.AppendLine($"  {r.Target.Source} {r.Target.Host}:{r.Target.Port} -> {r.Summary}");
            }
            h("AZURE METADATA (" + (st.Azure?.Source.Length > 0 ? st.Azure.Source : "IMDS") + ")");
            if (st.Azure != null)
            {
                if (!st.Azure.IsAzure) sb.AppendLine(st.Azure.Error);
                foreach (var kv in st.Azure.Instance) sb.AppendLine($"  {kv.Key}: {kv.Value}");
                sb.AppendLine($"Scheduled events ({st.Azure.Events.Count}):");
                foreach (var x in st.Azure.Events) sb.AppendLine($"  {x.Type} {x.Status} notBefore={x.NotBefore} duration={x.DurationSec}s {x.Description}");
            }

            var pools = st.Pools;
            h("KERNEL POOL TAGS");
            if (pools != null)
            {
                if (pools.Error != null) sb.AppendLine(pools.Error);
                foreach (var t in pools.TopPaged) sb.AppendLine($"  paged    {t.Tag} {f(t.PagedMB)} MB (Δ {f(t.PagedDeltaMB)} MB)");
                foreach (var t in pools.TopNonPaged) sb.AppendLine($"  nonpaged {t.Tag} {f(t.NonPagedMB)} MB (Δ {f(t.NonPagedDeltaMB)} MB)");
            }

            h("EVENTS (last 30 minutes)");
            var cut = DateTime.Now.AddMinutes(-30);
            foreach (var ev in st.Events.Snapshot().Where(x => x.Time >= cut).OrderBy(x => x.Time))
                sb.AppendLine($"{ev.Time:HH:mm:ss.fff} {ev.Level,-8} {ev.Short} [{ev.Provider} {ev.Id}] {OneLine(ev.Message, 400)}");

            h("MONITOR HEALTH");
            sb.AppendLine(Json.Serialize(e.Store.Describe()));
            foreach (var j in e.Scheduler.Stats) sb.AppendLine($"  {j.Name,-16} runs {j.Runs} fail {j.Failures} timeouts {j.Timeouts} avg {j.AvgMs:0} ms max {j.MaxMs:0} ms {(j.Hung ? "HUNG" : "")} {j.LastError}");
            sb.AppendLine("Recent log:");
            foreach (var l in Log.Snapshot().Skip(Math.Max(0, Log.Snapshot().Length - 60))) sb.AppendLine("  " + l);
            return sb.ToString();
        }

        private static string Trunc(string s, int n) => s == null ? "" : s.Length > n ? s.Substring(0, n - 1) + "…" : s;
        private static string OneLine(string s, int n) => Trunc((s ?? "").Replace("\r", " ").Replace("\n", " "), n);
    }
}
