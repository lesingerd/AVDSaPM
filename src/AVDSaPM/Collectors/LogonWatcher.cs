using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using AVDSaPM.Core;

namespace AVDSaPM.Collectors
{
    public sealed class LogonTrace
    {
        public int SessionId; public string User = "", Kind = "";
        public DateTime Start = DateTime.Now; public DateTime? LogonTime;
        public readonly Dictionary<string, double> Milestones = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        public readonly List<string> NewProcesses = new List<string>();
        public readonly List<string> Flags = new List<string>();
        public bool Ended, BlackScreen, RemoteApp; public string Evidence = ""; public int Samples;
        public double Elapsed => (DateTime.Now - Start).TotalSeconds;
        public string Summary =>
            $"{Start:MM-dd HH:mm:ss} s{SessionId} {User} [{Kind}] " +
            string.Join(", ", Milestones.OrderBy(m => m.Value).Select(m => $"{m.Key} {m.Value:0.0}s")) +
            (Flags.Count > 0 ? "  FLAGS: " + string.Join("; ", Flags) : "");
        public Rec ToRec() => new Rec
        {
            { "kind", "summary" }, { "session", SessionId }, { "user", User }, { "trigger", Kind }, { "start", Start }, { "logonTime", LogonTime },
            { "milestones", Milestones.OrderBy(m => m.Value).ToDictionary(m => m.Key, m => (object)Math.Round(m.Value, 1)) },
            { "flags", Flags }, { "blackScreen", BlackScreen }, { "remoteApp", RemoteApp }, { "evidence", Evidence }, { "samples", Samples },
            { "newProcesses", NewProcesses.Take(300).ToList() },
        };
    }

    public sealed class LogonTraceStore
    {
        private readonly LinkedList<LogonTrace> _l = new LinkedList<LogonTrace>();
        public void Add(LogonTrace t) { lock (_l) { _l.AddFirst(t); while (_l.Count > 100) _l.RemoveLast(); } }
        public List<LogonTrace> Snapshot() { lock (_l) return _l.ToList(); }
    }

    /// <summary>
    /// Detects logons and reconnects and traces each one at 1 s resolution: process milestones,
    /// new processes, session CPU, FSLogix service CPU and the in-session agent's taskbar report.
    /// Raises "suspected black screen" and captures an evidence snapshot when the shell is late.
    /// </summary>
    public sealed class LogonWatcher : Collector
    {
        public override string Name => "logon-watcher";
        public override int IntervalSeconds(Config c) => 1;
        public override int TimeoutSeconds => 30;

        private static readonly string[] MilestoneNames =
        {
            "winlogon.exe", "LogonUI.exe", "userinit.exe", "explorer.exe", "sihost.exe", "ShellExperienceHost.exe", "StartMenuExperienceHost.exe",
            "SearchHost.exe", "SearchApp.exe", "ctfmon.exe", "rdpclip.exe", "rdpinit.exe", "rdpshell.exe", "taskhostw.exe", "dwm.exe", "fontdrvhost.exe",
            "TextInputHost.exe", "frxtray.exe", "OneDrive.exe", "ms-teams.exe", "Teams.exe", "msedge.exe", "AVDSaPM.exe", "gpscript.exe", "cmd.exe", "powershell.exe", "wscript.exe", "cscript.exe",
        };

        private readonly Dictionary<int, (DateTime? logon, string state, string user)> _known = new Dictionary<int, (DateTime?, string, string)>();
        private readonly Dictionary<int, LogonTrace> _active = new Dictionary<int, LogonTrace>();
        private readonly Dictionary<int, HashSet<string>> _seenPids = new Dictionary<int, HashSet<string>>();
        private readonly Dictionary<string, long> _cpuPrev = new Dictionary<string, long>();
        private DateTime _cpuPrevTime;
        private bool _first = true;
        private IntPtr _buf = IntPtr.Zero; private int _bufSize = 1 << 20;
        private DateTime _lastSessionPoll = DateTime.MinValue;
        private volatile bool _poke;

        /// <summary>Called from the service's OnSessionChange so detection does not wait for the poll.</summary>
        public void Poke() => _poke = true;

        public IReadOnlyList<LogonTrace> Active { get { lock (_active) return _active.Values.ToList(); } }

        public override void Collect(Engine e)
        {
            var now = DateTime.Now;
            if (_poke || _active.Count > 0 || (now - _lastSessionPoll).TotalSeconds >= 2)
            {
                _poke = false; _lastSessionPoll = now;
                DetectLogons(e);
            }
            if (_active.Count == 0) return;
            var procs = ProcessCollector.ReadRaw(ref _buf, ref _bufSize);
            if (_bufSize > 64 << 20) { Marshal.FreeHGlobal(_buf); _buf = IntPtr.Zero; _bufSize = 1 << 20; }
            double secs = _cpuPrevTime == default ? 0 : (DateTime.UtcNow - _cpuPrevTime).TotalSeconds;
            var cpu = new Dictionary<string, double>();
            var next = new Dictionary<string, long>();
            foreach (var p in procs)
            {
                next[p.Key] = p.CpuTime100ns;
                if (secs > 0 && _cpuPrev.TryGetValue(p.Key, out var old)) cpu[p.Key] = (p.CpuTime100ns - old) / (secs * 1e7 * Environment.ProcessorCount) * 100;
            }
            _cpuPrev.Clear(); foreach (var kv in next) _cpuPrev[kv.Key] = kv.Value;
            _cpuPrevTime = DateTime.UtcNow;

            foreach (var t in _active.Values.ToList()) Trace(e, t, procs, cpu);
        }

        private void DetectLogons(Engine e)
        {
            var sessions = SessionCollector.Enumerate();
            var ids = new HashSet<int>();
            foreach (var s in sessions)
            {
                if (s.SessionId == 0 || s.State == "Listen") continue;
                ids.Add(s.SessionId);
                _known.TryGetValue(s.SessionId, out var k);
                bool hasUser = !string.IsNullOrEmpty(s.User);
                string kind = null;
                if (_first)
                {
                    if (hasUser && s.LogonTime.HasValue && (DateTime.Now - s.LogonTime.Value).TotalSeconds < 120) kind = "logon (in progress at start)";
                }
                else if (!_known.ContainsKey(s.SessionId)) kind = hasUser ? "logon" : "connect";
                else if (hasUser && s.LogonTime != k.logon && s.LogonTime.HasValue) kind = "logon";
                else if (hasUser && k.state == "Disconnected" && (s.State == "Active" || s.State == "Connected")) kind = "reconnect";
                else if (hasUser && string.IsNullOrEmpty(k.user)) kind = "logon";
                _known[s.SessionId] = (s.LogonTime, s.State, s.User);

                if (kind != null && !_active.ContainsKey(s.SessionId))
                {
                    var t = new LogonTrace { SessionId = s.SessionId, User = s.Account, Kind = kind, LogonTime = s.LogonTime };
                    lock (_active) _active[s.SessionId] = t;
                    _seenPids[s.SessionId] = new HashSet<string>();
                    e.Store.Write("logon", new Rec { { "kind", "start" }, { "session", s.SessionId }, { "user", s.Account }, { "trigger", kind },
                        { "logonTime", s.LogonTime }, { "client", s.ClientName }, { "clientBuild", s.ClientBuild }, { "state", s.State } });
                    Log.Info("logon", $"tracing {kind} of session {s.SessionId} ({s.Account})");
                }
                else if (kind != null && _active.TryGetValue(s.SessionId, out var at) && string.IsNullOrEmpty(at.User) && hasUser)
                { at.User = s.Account; at.Kind = "logon (after connect)"; at.LogonTime = s.LogonTime; } // connect -> logon in the same trace
            }
            foreach (var gone in _known.Keys.Where(id => !ids.Contains(id)).ToList())
            {
                _known.Remove(gone);
                if (_active.TryGetValue(gone, out var t)) { t.Flags.Add("session ended during trace"); Finish(e, t); }
            }
            _first = false;
        }

        private void Trace(Engine e, LogonTrace t, List<ProcInfo> procs, Dictionary<string, double> cpu)
        {
            double el = t.Elapsed;
            var mine = procs.Where(p => p.SessionId == t.SessionId).ToList();
            var seen = _seenPids[t.SessionId];
            var newOnes = new List<string>();
            foreach (var p in mine)
            {
                if (!seen.Add(p.Key)) continue;
                newOnes.Add(p.Name + "(" + p.Pid + ")");
                t.NewProcesses.Add($"{el:0.0}s {p.Name} ({p.Pid}) parent {p.ParentPid}");
                var m = MilestoneNames.FirstOrDefault(n => n.Equals(p.Name, StringComparison.OrdinalIgnoreCase));
                if (m != null && !t.Milestones.ContainsKey(m + " start")) t.Milestones[m + " start"] = Math.Round(el, 1);
            }
            foreach (var name in new[] { "userinit.exe", "LogonUI.exe", "gpscript.exe" })
                if (t.Milestones.ContainsKey(name + " start") && !t.Milestones.ContainsKey(name + " exit") && !mine.Any(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
                    t.Milestones[name + " exit"] = Math.Round(el, 1);

            bool explorer = mine.Any(p => p.Name.Equals("explorer.exe", StringComparison.OrdinalIgnoreCase));
            t.RemoteApp = mine.Any(p => p.Name.Equals("rdpinit.exe", StringComparison.OrdinalIgnoreCase) || p.Name.Equals("rdpshell.exe", StringComparison.OrdinalIgnoreCase));
            bool rdpshell = mine.Any(p => p.Name.Equals("rdpshell.exe", StringComparison.OrdinalIgnoreCase));
            bool? taskbar = AgentTaskbar(t.SessionId, t.Start);
            if (taskbar == true && !t.Milestones.ContainsKey("taskbar ready (agent)")) t.Milestones["taskbar ready (agent)"] = Math.Round(el, 1);
            bool shellReady = t.RemoteApp ? rdpshell : explorer && taskbar != false;

            double sessCpu = mine.Sum(p => cpu.TryGetValue(p.Key, out var c) ? c : 0);
            var top = mine.Select(p => (p, c: cpu.TryGetValue(p.Key, out var c) ? c : 0)).OrderByDescending(x => x.c).Take(3).Select(x => $"{x.p.Name} {x.c:0}%").ToList();
            double frx = procs.Where(p => p.Name.Equals("frxsvc.exe", StringComparison.OrdinalIgnoreCase)).Sum(p => cpu.TryGetValue(p.Key, out var c) ? c : 0);
            t.Samples++;
            e.Store.Write("logon", new Rec
            {
                { "kind", "sample" }, { "session", t.SessionId }, { "t", Math.Round(el, 1) }, { "procs", mine.Count }, { "sessCpu", sessCpu },
                { "sysCpu", e.State.System?.CpuPct }, { "availMB", e.State.System?.AvailPhysMB }, { "frxsvcCpu", frx }, { "top", top },
                { "explorer", explorer }, { "taskbar", taskbar }, { "new", newOnes.Count > 0 ? newOnes : null },
                { "diskMs", e.State.Counters?.DiskLatencyMaxMs }, { "smbMs", e.State.Counters?.SmbLatencyMaxMs },
            });

            int threshold = e.Config.GetInt("BlackScreenSeconds", 10, 3600);
            if (!t.BlackScreen && el >= threshold && !shellReady && t.Kind.StartsWith("logon"))
            {
                t.BlackScreen = true;
                bool userinit = mine.Any(p => p.Name.Equals("userinit.exe", StringComparison.OrdinalIgnoreCase));
                string why = !explorer && !t.RemoteApp ? "explorer.exe not running" : t.RemoteApp ? "rdpshell.exe not running" : "explorer running but agent reports no taskbar";
                if (userinit) why += "; userinit.exe still running (logon scripts / GP / profile)";
                if (!t.Milestones.ContainsKey("userinit.exe start")) why += "; userinit.exe never started (stuck before shell: profile load / FSLogix attach / GP)";
                t.Flags.Add($"SUSPECTED BLACK SCREEN at {el:0}s: {why}");
                e.Alerts.Raise("blackscreen:" + t.SessionId + ":" + t.Start.Ticks, AlertSeverity.Critical, "Logon",
                    $"Suspected black screen in session {t.SessionId} ({t.User}) after {el:0}s: {why}");
                try { t.Evidence = SnapshotBuilder.Capture(e, t.SessionId, "blackscreen-s" + t.SessionId, t); }
                catch (Exception ex) { Log.Error("logon", "evidence capture failed", ex); }
            }
            if (t.BlackScreen && shellReady && !t.Milestones.ContainsKey("shell recovered"))
            {
                t.Milestones["shell recovered"] = Math.Round(el, 1);
                t.Flags.Add($"shell appeared after {el:0}s");
            }
            if (el >= e.Config.GetInt("LogonTraceSeconds", 30, 3600)) Finish(e, t);
        }

        private void Finish(Engine e, LogonTrace t)
        {
            if (t.Ended) return;
            t.Ended = true;
            lock (_active) _active.Remove(t.SessionId);
            _seenPids.Remove(t.SessionId);
            if (!t.Milestones.ContainsKey("explorer.exe start") && !t.RemoteApp && t.Kind.StartsWith("logon")) t.Flags.Add("explorer.exe never started during trace");
            e.State.Logons.Add(t);
            e.Store.Write("logon", t.ToRec());
            Log.Info("logon", "trace complete: " + t.Summary);
        }

        /// <summary>Reads the agent heartbeat for a session: true/false taskbar, or null if no fresh agent report.</summary>
        private static bool? AgentTaskbar(int session, DateTime since)
        {
            try
            {
                var f = Path.Combine(Config.StateDir, "agent-s" + session + ".json");
                if (!File.Exists(f) || File.GetLastWriteTime(f) < since) return null;
                var o = Json.Parse(File.ReadAllText(f));
                return Json.Path(o, "taskbar") as bool?;
            }
            catch { return null; }
        }
    }
}
