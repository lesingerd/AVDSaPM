using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.ServiceProcess;
using System.Threading;
using System.Windows.Forms;
using AVDSaPM.Collectors;
using AVDSaPM.Core;
using AVDSaPM.Service;
using AVDSaPM.UI;

namespace AVDSaPM
{
    public static class Program
    {
        public static Engine CurrentEngine;
        public static bool ConsoleAttached;
        public static event Action ShowRequested;

        private static readonly ManualResetEvent ExitEvent = new ManualResetEvent(false);
        private static string[] _args = new string[0];
        private static Mutex _mutex;
        private static int _exitCode;
        private static string _exitReason = "exit";
        private static Thread _uiThread;
        private static volatile TrayContext _tray;
        private static volatile SynchronizationContext _uiSync;
        private static int _uiFailures;
        private static bool _relaunched;
        private static volatile string _uiRestartReason;
        /// <summary>The user has the main window open (it is reopened after a UI rebuild or relaunch).</summary>
        public static volatile bool UiWantVisible;
        public static int UiFailureCount => _uiFailures;
        /// <summary>Test hook: --simulate-ui-errors N makes every status refresh throw until the UI has failed N times.</summary>
        public static bool SimulateUiError => int.TryParse(Value("--simulate-ui-errors"), out int n) && _uiFailures < n;

        [DllImport("kernel32.dll")] private static extern bool AttachConsole(int pid);
        [DllImport("kernel32.dll")] private static extern bool AllocConsole();

        public const string Usage =
@"AVDSaPM - AVD Stability and Performance Monitor

  AVDSaPM.exe                       Tray monitor for this session (no admin needed)
  AVDSaPM.exe --share \\srv\share   ...and save the share path to AVDSaPM.ini next to the exe
  AVDSaPM.exe --install [--share p] Install the logon-tracing service (admin)
  AVDSaPM.exe --uninstall           Remove the service (admin)
  AVDSaPM.exe --console             Run the collector in a console window (debug / no install)
  AVDSaPM.exe --snapshot [folder]   Write one full diagnostic snapshot and exit
  AVDSaPM.exe --platform            Print the detected hosting platform (Azure / Azure Local / ...) and exit
  AVDSaPM.exe --write-config <file> Write a commented configuration template and exit
  AVDSaPM.exe --version             Print the version and exit
  Options: --minimized  --show  --headless  --redact  --verbose";

        [STAThread]
        public static int Main(string[] args)
        {
            _args = args ?? new string[0];
            if (Has("--redact")) Redactor.Enabled = true;
            if (Has("--verbose")) Log.Verbose = true;
            if (Has("--help") || Has("/?") || Has("-h")) { Console(); Say(Usage); return 0; }
            if (Has("--version")) { Console(); Say(typeof(Program).Assembly.GetName().Version.ToString(3)); return 0; }
            if (Has("--write-config"))
            {
                Console();
                var path = Value("--write-config");
                if (string.IsNullOrEmpty(path)) { Say("--write-config needs a file path"); return 2; }
                try { File.WriteAllLines(path, Config.NewFileHeader()); Say("Configuration template written to " + path); return 0; }
                catch (Exception ex) { Say("Cannot write " + path + ": " + ex.Message); return 1; }
            }
            if (Has("--platform"))
            {
                Console();
                var p = PlatformCollector.Detect(Config.Load().Get("Platform"));
                Say($"Platform: {p.Label} ({p.Confidence})");
                foreach (var x in p.Evidence) Say("  evidence: " + x);
                foreach (var kv in p.Arc) Say($"  arc {kv.Key}: {kv.Value}");
                foreach (var x in p.Notes) Say("  note: " + x);
                return 0;
            }

            var cfg = Config.Load();
            if (Value("--share") is string share && !Has("--install"))
            {
                var saved = cfg.Save("SharePath", share);
                Log.Info("config", saved != null ? "SharePath saved to " + saved : "SharePath could not be saved (used for this run only)");
            }
            if (cfg.GetBool("Redact")) Redactor.Enabled = true;

            try
            {
                if (Has("--service")) { ServiceBase.Run(new MonitorService()); return 0; }
                if (Has("--install")) { Console(); return Installer.Install(Value("--share"), Say); }
                if (Has("--uninstall")) { Console(); return Installer.Uninstall(Say); }
                if (Has("--console")) return RunConsole(cfg);
                if (Has("--snapshot")) return RunSnapshot(cfg, Value("--snapshot"));
                if (Has("--screenshots")) return Screenshots.Run(cfg, Value("--screenshots") ?? ".");
                return RunAgent(cfg);
            }
            catch (Exception ex)
            {
                Log.Error("main", "fatal", ex);
                Log.EventLogFallback("Fatal: " + Log.Describe(ex), EventLogEntryType.Error);
                return 1;
            }
        }

        // ------------------------------------------------------------ argument helpers
        public static bool Has(string flag) => _args.Any(a => a.Equals(flag, StringComparison.OrdinalIgnoreCase));
        public static string Value(string flag)
        {
            for (int i = 0; i < _args.Length - 1; i++)
                if (_args[i].Equals(flag, StringComparison.OrdinalIgnoreCase) && !_args[i + 1].StartsWith("--")) return _args[i + 1];
            return null;
        }

        private static void Console()
        {
            if (ConsoleAttached) return;
            ConsoleAttached = AttachConsole(-1) || AllocConsole();
            if (ConsoleAttached) { try { System.Console.WriteLine(); } catch { } }
        }

        private static void Say(string s)
        {
            if (ConsoleAttached) System.Console.WriteLine(s); else Log.Info("main", s);
        }

        // ------------------------------------------------------------ agent (tray / headless)
        private static int RunAgent(Config cfg)
        {
            if (Value("--takeover") is string tp && int.TryParse(tp, out int oldPid))
            {
                try { using (var old = Process.GetProcessById(oldPid)) old.WaitForExit(60000); } catch { }
                _relaunched = true;
            }
            if (Value("--ui-failures") is string uf) int.TryParse(uf, out _uiFailures);

            _mutex = new Mutex(false, @"Local\AVDSaPM.Agent");
            bool owned;
            try { owned = _mutex.WaitOne(_relaunched ? 30000 : 3000); } catch (AbandonedMutexException) { owned = true; }
            if (!owned)
            {
                // Another instance is running in this session: ask it to show its window.
                try { using (var ev = EventWaitHandle.OpenExisting(@"Local\AVDSaPM.Show")) ev.Set(); } catch { }
                return 0;
            }

            var engine = new Engine(Role.Agent, cfg) { Headless = Has("--headless") };
            CurrentEngine = engine;
            if (engine.SessionId == 0) engine.Headless = true; // no interactive desktop in session 0
            SelfMonitor.RestartRequested += why => Relaunch("self-restart: " + why);
            engine.Start();
            if (_relaunched) Log.Info("main", "relaunched instance took over");

            var show = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\AVDSaPM.Show");
            new Thread(() =>
            {
                while (WaitHandle.WaitAny(new WaitHandle[] { show, ExitEvent }) == 0)
                {
                    // One handler at a time: a handler left behind by a dead UI thread must not block the live one.
                    var handlers = ShowRequested?.GetInvocationList() ?? new Delegate[0];
                    foreach (Action h in handlers) { try { h(); } catch (Exception ex) { Log.Debug("ui", "show request: " + ex.Message); } }
                }
            }) { IsBackground = true, Name = "show-signal" }.Start();

            if (!engine.Headless) StartUi(engine, showWindow: Has("--show") || (!Has("--agent") && !Has("--minimized")));
            else AgentStatus.UiState = "headless";

            ExitEvent.WaitOne();
            StopUi();
            engine.Stop(_exitReason);
            try { _mutex.ReleaseMutex(); } catch { }
            IconFactory.Release();
            return _exitCode;
        }

        private static void StartUi(Engine e, bool showWindow)
        {
            _uiThread = new Thread(() => UiThread(e, showWindow)) { IsBackground = true, Name = "ui" };
            _uiThread.SetApartmentState(ApartmentState.STA);
            _uiThread.Start();
        }

        /// <summary>
        /// The UI lives on its own thread so that a failure to create windows (atom table
        /// exhaustion, desktop heap exhaustion) never stops data collection. It is retried with
        /// back-off; after repeated failures the process relaunches itself once (fresh WinForms state).
        /// </summary>
        private static void UiThread(Engine e, bool showWindow)
        {
            TrayContext ctx = null;
            DateTime runningSince = DateTime.MaxValue;
            string failure = null; Exception failureEx = null;
            _uiRestartReason = null;
            try
            {
                AgentStatus.UiState = "starting";
                try { Application.EnableVisualStyles(); } catch { }
                try { Application.SetCompatibleTextRenderingDefault(false); } catch { }
                try { Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException); } catch { }
                // Never show WinForms' modal "unhandled exception" dialog: it blocks the UI thread until
                // someone clicks it, and on an unstable session the next error arrives right behind it.
                // Errors are counted; a burst rebuilds the UI. The rebuild is posted, never done inside this
                // handler: exiting the thread here would drop this handler while WinForms is still
                // dispatching queued callbacks, and the next error would then get the default dialog.
                Application.ThreadException += (s, a) => Ui.Fault("UI thread", a.Exception);
                // Test hooks: --simulate-ui-failures N makes the first N UI starts fail like an exhausted
                // atom table; --simulate-ui-errors makes every refresh throw (exercises the rebuild path).
                if (int.TryParse(Value("--simulate-ui-failures"), out int sim) && _uiFailures < sim)
                    throw new System.ComponentModel.Win32Exception(8, "Not enough memory resources are available to process this command (simulated)");
                ctx = new TrayContext(e, showWindow);
                _tray = ctx;
                _uiSync = SynchronizationContext.Current;
                if (_uiFailures > 0) Log.Info("ui", $"UI started after {_uiFailures} failure(s)");
                runningSince = DateTime.UtcNow;
                Application.Run(ctx);
                if (_uiRestartReason != null && !ExitEvent.WaitOne(0)) failure = _uiRestartReason;
            }
            catch (Exception ex)
            {
                failure = (runningSince == DateTime.MaxValue ? "UI could not start: " : "UI failed: ") + ex.GetType().Name + ": " + ex.Message;
                failureEx = ex;
            }
            finally
            {
                _tray = null; _uiSync = null;
                try { ctx?.Dispose(); } catch { }
            }
            if (ExitEvent.WaitOne(0)) return;
            if (failure != null)
            {
                // A UI that ran fine for a long time before failing starts the escalation from scratch.
                if (runningSince != DateTime.MaxValue && (DateTime.UtcNow - runningSince).TotalMinutes >= 30) _uiFailures = 0;
                _uiFailures++;
                AgentStatus.UiFailures = _uiFailures;
                AgentStatus.UiState = "failed";
                AgentStatus.LastUiError = failure;
                int g = -1, u = -1;
                try { g = AtomCollector.Scan(false, false).count; u = AtomCollector.Scan(true, false).count; } catch { }
                Log.Error("ui", $"{failure} (failure #{_uiFailures}; global atoms {g}, user atoms {u}) - collection continues, UI will be retried", failureEx);
                try { e.Store?.Write("ui-failure", new Rec { { "failures", _uiFailures }, { "error", failure }, { "globalAtoms", g }, { "userAtoms", u } }); } catch { }
            }
            else if (AgentStatus.UiState == "running") AgentStatus.UiState = "restarting";
            int delay = Math.Min(300, 15 * (1 << Math.Min(5, Math.Max(0, _uiFailures - 1))));
            if (_uiFailures >= 3 && _uiFailures % 3 == 0 && !Has("--no-relaunch"))
            {
                Relaunch($"UI failed {_uiFailures} times - starting a fresh process");
                return;
            }
            bool show = UiWantVisible;
            Log.Info("ui", $"retrying UI in {delay}s" + (show ? " (window will reopen)" : ""));
            new Thread(() => { if (!ExitEvent.WaitOne(delay * 1000)) StartUi(e, show); }) { IsBackground = true, Name = "ui-retry" }.Start();
        }

        /// <summary>
        /// Rebuilds the UI (fresh windows and handles) without stopping collection. Safe from any
        /// thread and from inside error handlers: the exit is posted to the UI message loop.
        /// </summary>
        public static void RequestUiRestart(string reason)
        {
            var sync = _uiSync; var t = _tray;
            if (sync == null || t == null || _uiRestartReason != null) return;
            _uiRestartReason = reason;
            Log.Warn("ui", "rebuilding the UI: " + reason);
            try { sync.Post(_ => { try { t.ExitThread(); } catch { } }, null); } catch { }
        }

        private static void StopUi()
        {
            var sync = _uiSync; var t = _tray;
            if (sync != null && t != null)
            {
                try { sync.Post(_ => { try { t.ExitThread(); } catch { } }, null); } catch { }
                _uiThread?.Join(3000);
            }
        }

        /// <summary>Starts a fresh copy of this process (which waits for us to exit) and exits.</summary>
        public static void Relaunch(string reason)
        {
            try
            {
                var keep = new List<string>();
                for (int i = 0; i < _args.Length; i++)
                {
                    if (_args[i].Equals("--takeover", StringComparison.OrdinalIgnoreCase) || _args[i].Equals("--ui-failures", StringComparison.OrdinalIgnoreCase)) { i++; continue; }
                    if (_args[i].Equals("--share", StringComparison.OrdinalIgnoreCase)) { i++; continue; } // already saved
                    if (_args[i].Equals("--show", StringComparison.OrdinalIgnoreCase)) continue;
                    keep.Add(_args[i]);
                }
                if (UiWantVisible) keep.Add("--show");   // the user had the window open: reopen it
                else if (!keep.Contains("--minimized") && !keep.Contains("--agent")) keep.Add("--minimized");
                keep.Add("--takeover"); keep.Add(Process.GetCurrentProcess().Id.ToString());
                keep.Add("--ui-failures"); keep.Add(_uiFailures.ToString());
                var psi = new ProcessStartInfo(Config.ExePath, string.Join(" ", keep.Select(a => a.Contains(" ") ? "\"" + a + "\"" : a))) { UseShellExecute = false };
                Process.Start(psi);
                Log.Warn("main", "relaunching: " + reason);
                CurrentEngine?.Store?.Write("lifecycle", new Rec { { "event", "relaunch" }, { "reason", reason } });
            }
            catch (Exception ex) { Log.Error("main", "relaunch failed - continuing in this process", ex); return; }
            RequestExit("relaunch: " + reason, 0);
        }

        public static void RequestExit(string reason, int code)
        {
            _exitReason = reason; _exitCode = code;
            ExitEvent.Set();
        }

        /// <summary>User chose Exit: remember it for this logon so the service does not relaunch us.</summary>
        public static void UserExit()
        {
            try
            {
                var e = CurrentEngine;
                var ses = SessionCollector.Enumerate().FirstOrDefault(s => s.SessionId == e?.SessionId);
                if (ses?.LogonTime != null)
                {
                    Directory.CreateDirectory(Config.StateDir);
                    File.WriteAllText(AgentSupervisor.ExitFlag(ses.SessionId), ses.LogonTime.Value.ToFileTime().ToString());
                }
                e?.Store?.Write("lifecycle", new Rec { { "event", "user-exit" } });
            }
            catch { }
            _tray?.ExitThread();
            RequestExit("user exit", 0);
        }

        // ------------------------------------------------------------ console / snapshot
        private static int RunConsole(Config cfg)
        {
            Console();
            var engine = new Engine(Role.Console, cfg);
            CurrentEngine = engine;
            System.Console.CancelKeyPress += (s, a) => { a.Cancel = true; RequestExit("ctrl+c", 0); };
            SelfMonitor.RestartRequested += why => Say("SELF-RESTART REQUESTED: " + why);
            engine.Start();
            Say("Running. Data: " + engine.Store.PrimaryRoot + "   Press Ctrl+C to stop.");
            while (!ExitEvent.WaitOne(30000))
            {
                var s = engine.State.System;
                if (s != null) Say($"[{DateTime.Now:HH:mm:ss}] CPU {s.CpuPct:0}%  avail {s.AvailPhysMB:0} MB  commit {s.CommitPct:0}%  paged {s.PagedMB:0} MB  nonpaged {s.NonPagedMB:0} MB  handles {s.Handles:N0}  alerts {engine.Alerts.Active().Count}");
                foreach (var a in engine.Alerts.Active().Take(5)) Say("   [" + a.Severity + "] " + a.Category + ": " + a.Message);
            }
            engine.Stop(_exitReason);
            return 0;
        }

        private static int RunSnapshot(Config cfg, string folder)
        {
            Console();
            var engine = new Engine(Role.Snapshot, cfg);
            CurrentEngine = engine;
            engine.Start();
            Say("Collecting (up to 60 s)…");
            var until = DateTime.UtcNow.AddSeconds(60);
            Thread.Sleep(20000); // let rate-based counters get two samples
            while (DateTime.UtcNow < until && engine.Scheduler.Stats.Any(j => j.Runs == 0 && j.IntervalSec < 600 && j.Name != "leaks")) Thread.Sleep(1000);
            var text = SnapshotBuilder.Build(engine, engine.InUserSession ? (int?)engine.SessionId : null, "cli");
            var file = SnapshotBuilder.Capture(engine, engine.InUserSession ? (int?)engine.SessionId : null, "cli");
            if (engine.InUserSession) AtomCollector.DumpToStore(engine, reason: "cli");
            if (!string.IsNullOrEmpty(folder))
            {
                try { Directory.CreateDirectory(folder); var p = Path.Combine(folder, file); File.WriteAllText(p, text); Say("Snapshot: " + p); }
                catch (Exception ex) { Say("Could not write to " + folder + ": " + ex.Message); }
            }
            Say("Snapshot written to: " + Path.Combine(engine.Store.PrimaryRoot ?? "(memory)", Environment.MachineName, DateTime.Now.ToString("yyyy-MM-dd"), file));
            Thread.Sleep(2000);
            engine.Stop("snapshot complete");
            return 0;
        }
    }
}
