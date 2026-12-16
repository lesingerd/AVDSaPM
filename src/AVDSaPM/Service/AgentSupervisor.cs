using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using AVDSaPM.Collectors;
using AVDSaPM.Core;

namespace AVDSaPM.Service
{
    /// <summary>
    /// Service-side: keeps one agent running in every user session. Waits until userinit.exe has
    /// started (profile / FSLogix attach finished) so it never interferes with profile loading.
    /// Relaunches crashed agents with exponential back-off, forever, and switches to --headless
    /// after repeated UI failures (atom table exhaustion). Honours a user's explicit Exit.
    /// </summary>
    public sealed class AgentSupervisor : Collector
    {
        public override string Name => "agent-supervisor";
        public override int IntervalSeconds(Config c) => 15;
        public override int TimeoutSeconds => 60;
        public override int InitialDelaySeconds => 10;
        public override bool AppliesTo(Engine e) => e.Role == Role.Service && !e.Config.Get("SessionAgent").Equals("Off", StringComparison.OrdinalIgnoreCase);

        private sealed class S { public DateTime LastLaunch = DateTime.MinValue, AliveSince = DateTime.MinValue; public int Failures, Pid; public DateTime? Logon; }
        private readonly Dictionary<int, S> _s = new Dictionary<int, S>();

        public static string ExitFlag(int session) => Path.Combine(Config.StateDir, "exit-s" + session + ".flag");

        public override void Collect(Engine e)
        {
            var procs = e.State.Processes?.All;
            if (procs == null) return;
            string exeName = Path.GetFileName(Config.ExePath);
            var now = DateTime.UtcNow;
            var live = new HashSet<int>();
            foreach (var ses in e.State.Sessions.Where(x => x.SessionId != 0 && !string.IsNullOrEmpty(x.User) && (x.State == "Active" || x.State == "Connected")))
            {
                live.Add(ses.SessionId);
                if (!_s.TryGetValue(ses.SessionId, out var st) || st.Logon != ses.LogonTime) { st = new S { Logon = ses.LogonTime }; _s[ses.SessionId] = st; }
                var inSession = procs.Where(p => p.SessionId == ses.SessionId).ToList();
                var agent = inSession.FirstOrDefault(p => p.Name.Equals(exeName, StringComparison.OrdinalIgnoreCase));
                if (agent != null)
                {
                    if (st.AliveSince == DateTime.MinValue) st.AliveSince = now;
                    if ((now - st.AliveSince).TotalMinutes >= 5) st.Failures = 0;
                    continue;
                }
                if (st.AliveSince != DateTime.MinValue || (st.LastLaunch != DateTime.MinValue && (now - st.LastLaunch).TotalSeconds < 120 && st.Pid != 0))
                {
                    // we had an agent and it is gone
                    if (st.AliveSince == DateTime.MinValue || (now - st.AliveSince).TotalMinutes < 5) st.Failures++;
                    st.AliveSince = DateTime.MinValue; st.Pid = 0;
                    Log.Warn("supervisor", $"agent in session {ses.SessionId} is not running (failures {st.Failures})");
                }
                if (UserExited(ses)) continue;
                // don't start during profile load: wait for userinit (or 3 minutes as a fallback)
                bool profileDone = inSession.Any(p => p.Name.Equals("userinit.exe", StringComparison.OrdinalIgnoreCase) || p.Name.Equals("explorer.exe", StringComparison.OrdinalIgnoreCase) || p.Name.Equals("rdpinit.exe", StringComparison.OrdinalIgnoreCase))
                                   || (ses.LogonTime.HasValue && (DateTime.Now - ses.LogonTime.Value).TotalMinutes >= 3);
                if (!profileDone) continue;
                int backoff = st.Failures == 0 ? 0 : Math.Min(600, 30 * (1 << Math.Min(5, st.Failures - 1)));
                if ((now - st.LastLaunch).TotalSeconds < Math.Max(30, backoff)) continue;

                bool headless = e.Config.Get("SessionAgent").Equals("Headless", StringComparison.OrdinalIgnoreCase) || st.Failures >= 3 || AgentUiFailures(ses.SessionId) >= 3;
                string args = "--agent" + (headless ? " --headless" : "");
                st.LastLaunch = now;
                int pid = SessionLauncher.Launch(ses.SessionId, Config.ExePath, args, out string err);
                st.Pid = pid;
                e.Store.Write("lifecycle", new Rec { { "event", "agent-launch" }, { "session", ses.SessionId }, { "pid", pid }, { "args", args }, { "error", err }, { "failures", st.Failures } });
                if (pid == 0) Log.Warn("supervisor", $"agent launch in session {ses.SessionId} failed: {err}");
                else Log.Info("supervisor", $"agent launched in session {ses.SessionId} pid {pid} {args}");
            }
            foreach (var k in _s.Keys.Where(k => !live.Contains(k)).ToList()) _s.Remove(k);
        }

        private static bool UserExited(SessionInfo ses)
        {
            try
            {
                var f = ExitFlag(ses.SessionId);
                if (!File.Exists(f)) return false;
                var txt = File.ReadAllText(f).Trim();
                // flag is valid only for the logon it was written in
                return ses.LogonTime.HasValue && txt == ses.LogonTime.Value.ToFileTime().ToString();
            }
            catch { return false; }
        }

        private static int AgentUiFailures(int session)
        {
            try
            {
                var f = Path.Combine(Config.StateDir, "agent-s" + session + ".json");
                if (!File.Exists(f)) return 0;
                var o = Json.Parse(File.ReadAllText(f));
                return Convert.ToInt32(Json.Path(o, "uiFailures") ?? 0);
            }
            catch { return 0; }
        }
    }
}
