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
  Options: --minimized  --headless  --redact  --verbose";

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
                    try { ShowRequested?.Invoke(); } catch { }
                }
            }) { IsBackground = true, Name = "show-signal" }.Start();

            if (!engine.Headless) StartUi(engine, showWindow: !Has("--agent") && !Has("--minimized"));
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
            int threadExceptions = 0; DateTime window = DateTime.UtcNow;
            try
            {
                AgentStatus.UiState = "starting";
                try { Application.EnableVisualStyles(); } catch { }
                try { Application.SetCompatibleTextRenderingDefault(false); } catch { }
                try { Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException); } catch { }
                Application.ThreadException += (s, a) =>
                {
                    Log.Error("ui", "UI exception (UI keeps running)", a.Exception);
                    if ((DateTime.UtcNow - window).TotalMinutes > 1) { window = DateTime.UtcNow; threadExceptions = 0; }
                    if (++threadExceptions > 20) { Log.Error("ui", "too many UI exceptions - restarting UI"); AgentStatus.UiFailures++; Application.ExitThread(); }
                };
                // Test hook: --simulate-ui-failures N makes the first N UI starts fail like an exhausted atom table.
                if (int.TryParse(Value("--simulate-ui-failures"), out int sim) && _uiFailures < sim)
                    throw new System.ComponentModel.Win32Exception(8, "Not enough memory resources are available to process this command (simulated)");
                ctx = new TrayContext(e, showWindow);
                _tray = ctx;
                _uiSync = SynchronizationContext.Current;
                if (_uiFailures > 0) Log.Info("ui", $"UI started after {_uiFailures} failure(s)");
                Application.Run(ctx);
            }
            catch (Exception ex)
            {
                _uiFailures++;
                AgentStatus.UiFailures = _uiFailures;
                AgentStatus.UiState = "failed";
                AgentStatus.LastUiError = ex.GetType().Name + ": " + ex.Message;
                int g = -1, u = -1;
                try { g = AtomCollector.Scan(false, false).count; u = AtomCollector.Scan(true, false).count; } catch { }
                Log.Error("ui", $"UI could not start (failure #{_uiFailures}; global atoms {g}, user atoms {u}) - collection continues headless", ex);
                e.Store.Write("ui-failure", new Rec { { "failures", _uiFailures }, { "error", AgentStatus.LastUiError }, { "globalAtoms", g }, { "userAtoms", u } });
            }
            finally
            {
                _tray = null; _uiSync = null;
                try { ctx?.Dispose(); } catch { }
            }
            if (ExitEvent.WaitOne(0)) return;
            if (AgentStatus.UiState == "running") { AgentStatus.UiState = "restarting"; }
            int delay = Math.Min(300, 15 * (1 << Math.Min(5, Math.Max(0, _uiFailures - 1))));
            if (_uiFailures == 3 && !Has("--no-relaunch"))
            {
                Relaunch("UI failed 3 times - starting a fresh process");
                return;
            }
            Log.Info("ui", $"retrying UI in {delay}s");
            new Thread(() => { if (!ExitEvent.WaitOne(delay * 1000)) StartUi(e, false); }) { IsBackground = true, Name = "ui-retry" }.Start();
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
                    keep.Add(_args[i]);
                }
                if (!keep.Contains("--minimized") && !keep.Contains("--agent")) keep.Add("--minimized");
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
