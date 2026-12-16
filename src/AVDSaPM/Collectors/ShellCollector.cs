using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using AVDSaPM.Core;

namespace AVDSaPM.Collectors
{
    public sealed class ShellSnapshot
    {
        public DateTime Time;
        public bool TaskbarPresent, ShellWindowPresent;
        public int ExplorerPid;
        public List<string> HungWindows = new List<string>();
        public DateTime? FirstReady;
    }

    /// <summary>Process-wide agent status shared between the UI thread and the engine.</summary>
    public static class AgentStatus
    {
        public static volatile string UiState = "starting";
        public static int UiFailures;
        public static volatile string LastUiError = "";
    }

    /// <summary>
    /// In-session shell readiness (taskbar present?) and hung top-level windows. Also writes the
    /// agent heartbeat used by the service for black-screen detection and supervision.
    /// </summary>
    public sealed class ShellCollector : Collector
    {
        public override string Name => "shell";
        public override int IntervalSeconds(Config c) => 10;
        public override int TimeoutSeconds => 30;
        public override bool AppliesTo(Engine e) => e.InUserSession;
        private DateTime? _firstReady;
        private int _hungStreak;

        public override void Collect(Engine e)
        {
            var s = new ShellSnapshot { Time = DateTime.Now };
            s.TaskbarPresent = Native.FindWindow("Shell_TrayWnd", null) != IntPtr.Zero;
            s.ShellWindowPresent = Native.GetShellWindow() != IntPtr.Zero;
            var procs = e.State.Processes?.All;
            s.ExplorerPid = procs?.FirstOrDefault(p => p.SessionId == e.SessionId && p.Name.Equals("explorer.exe", StringComparison.OrdinalIgnoreCase))?.Pid ?? 0;

            var names = procs?.ToDictionary(p => p.Pid, p => p.Name) ?? new Dictionary<int, string>();
            var hung = new List<string>();
            var title = new StringBuilder(256);
            Native.EnumWindowsProc cb = (h, lp) =>
            {
                try
                {
                    if (!Native.IsWindowVisible(h) || Native.GetWindow(h, 4 /*GW_OWNER*/) != IntPtr.Zero) return true;
                    if (Native.IsHungAppWindow(h))
                    {
                        Native.GetWindowThreadProcessId(h, out int pid);
                        title.Length = 0; Native.GetWindowText(h, title, title.Capacity);
                        hung.Add((names.TryGetValue(pid, out var n) ? n : "pid " + pid) + " (" + pid + ")");
                    }
                }
                catch { }
                return hung.Count < 50;
            };
            Native.EnumWindows(cb, IntPtr.Zero);
            GC.KeepAlive(cb);
            s.HungWindows = hung.Distinct().ToList();

            if (s.TaskbarPresent && _firstReady == null)
            {
                _firstReady = DateTime.Now;
                var logon = e.State.Sessions.FirstOrDefault(x => x.SessionId == e.SessionId)?.LogonTime;
                e.Store.Write("shell", new Rec { { "event", "taskbar-ready" }, { "session", e.SessionId },
                    { "secondsSinceLogon", logon.HasValue ? (object)(DateTime.Now - logon.Value).TotalSeconds : null },
                    { "secondsSinceAgentStart", (DateTime.UtcNow - e.StartedUtc).TotalSeconds } });
            }
            s.FirstReady = _firstReady;
            e.State.Shell = s;

            _hungStreak = s.HungWindows.Count > 0 ? _hungStreak + 1 : 0;
            e.Alerts.Check("hung-windows", _hungStreak >= 3, AlertSeverity.Warning, "Session",
                () => "Not responding (>30s): " + string.Join(", ", s.HungWindows.Take(5)));
            e.Alerts.Check("no-taskbar", !s.TaskbarPresent && (DateTime.UtcNow - e.StartedUtc).TotalSeconds > 120 && e.State.Shell?.ExplorerPid == 0,
                AlertSeverity.Warning, "Session", () => "No taskbar / explorer in this session (black screen or RemoteApp session)");

            if (s.HungWindows.Count > 0 || (DateTime.UtcNow - e.StartedUtc).TotalSeconds < 600)
                e.Store.Write("shell", new Rec { { "taskbar", s.TaskbarPresent }, { "shellWindow", s.ShellWindowPresent }, { "explorerPid", s.ExplorerPid }, { "hung", s.HungWindows } });

            WriteHeartbeat(e, s);
        }

        private static void WriteHeartbeat(Engine e, ShellSnapshot s)
        {
            if (e.Role != Role.Agent) return;
            try
            {
                Directory.CreateDirectory(Config.StateDir);
                var a = e.State.Atoms;
                var hb = new Rec
                {
                    { "ts", DateTime.UtcNow }, { "pid", System.Diagnostics.Process.GetCurrentProcess().Id }, { "session", e.SessionId }, { "user", e.UserName },
                    { "taskbar", s.TaskbarPresent }, { "firstReady", s.FirstReady }, { "hung", s.HungWindows.Count },
                    { "uiState", AgentStatus.UiState }, { "uiFailures", AgentStatus.UiFailures }, { "headless", e.Headless },
                    { "atomsGlobal", a?.Global }, { "atomsUser", a?.User },
                };
                var path = Path.Combine(Config.StateDir, "agent-s" + e.SessionId + ".json");
                File.WriteAllText(path, hb.ToString());
            }
            catch (Exception ex) { Log.Debug("shell", "heartbeat: " + ex.Message); }
        }
    }
}
