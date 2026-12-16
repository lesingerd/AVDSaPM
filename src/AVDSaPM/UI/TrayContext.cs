using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Linq;
using System.Threading;
using System.Windows.Forms;
using AVDSaPM.Collectors;
using AVDSaPM.Core;

namespace AVDSaPM.UI
{
    public static class IconFactory
    {
        private static Icon _app;
        private static readonly Dictionary<int, Icon> State = new Dictionary<int, Icon>();
        private static readonly List<IntPtr> Handles = new List<IntPtr>();

        public static Icon App
        {
            get
            {
                if (_app != null) return _app;
                using (var s = typeof(IconFactory).Assembly.GetManifestResourceStream("AVDSaPM.ico"))
                    _app = s != null ? new Icon(s) : SystemIcons.Application;
                return _app;
            }
        }

        /// <summary>Tray icon with a status dot. Created once per state (no per-tick GDI allocations).</summary>
        public static Icon ForState(int level) // 0 ok, 1 warn, 2 crit, 3 unknown
        {
            lock (State)
            {
                if (State.TryGetValue(level, out var ic)) return ic;
                var size = SystemInformation.SmallIconSize;
                using (var src = new Icon(App, size))
                using (var bmp = new Bitmap(size.Width, size.Height))
                {
                    using (var g = Graphics.FromImage(bmp))
                    {
                        g.SmoothingMode = SmoothingMode.AntiAlias;
                        g.DrawIcon(src, new Rectangle(0, 0, size.Width, size.Height));
                        if (level != 3)
                        {
                            float d = size.Width * 0.45f;
                            var c = level == 2 ? Theme.Crit : level == 1 ? Color.FromArgb(255, 185, 0) : Color.FromArgb(16, 160, 16);
                            using (var b = new SolidBrush(c)) g.FillEllipse(b, size.Width - d - 0.5f, size.Height - d - 0.5f, d, d);
                            using (var p = new Pen(Color.White, Math.Max(1f, size.Width / 16f))) g.DrawEllipse(p, size.Width - d - 0.5f, size.Height - d - 0.5f, d, d);
                        }
                    }
                    IntPtr h = bmp.GetHicon();
                    Handles.Add(h);
                    ic = Icon.FromHandle(h);
                }
                State[level] = ic;
                return ic;
            }
        }

        public static void Release()
        {
            lock (State) { foreach (var h in Handles) Native.DestroyIcon(h); Handles.Clear(); State.Clear(); }
        }
    }

    /// <summary>Tray icon + lazily created main window. Runs on the dedicated UI thread.</summary>
    public sealed class TrayContext : ApplicationContext
    {
        private readonly Engine _e;
        private readonly NotifyIcon _icon;
        private readonly System.Windows.Forms.Timer _timer = new System.Windows.Forms.Timer { Interval = 3000 };
        private readonly SynchronizationContext _sync;
        private MainForm _form;
        private int _level = -1;
        private bool _toldAboutTray;
        private DateTime _lastBalloon = DateTime.MinValue;
        private readonly Action _showHandler;

        /// <summary>
        /// Creates the tray icon. The window is not created here: under atom / desktop-heap
        /// exhaustion that is what fails, and a constructor that throws half-way would leave
        /// handlers subscribed to a dead thread. A failed constructor cleans up after itself.
        /// </summary>
        public TrayContext(Engine e, bool showWindow)
        {
            _e = e;
            _sync = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();
            try
            {
                var menu = new ContextMenuStrip();
                menu.Items.Add("Open monitor", null, Ui.G("tray: open", (s, a) => ShowForm()));
                menu.Items.Add("Mark issue now…", null, Ui.G("tray: mark issue", (s, a) => { if (ShowForm()) _form.MarkIssue(); }));
                menu.Items.Add("Capture snapshot", null, Ui.G("tray: snapshot", (s, a) => { if (ShowForm()) _form.Snapshot("tray"); }));
                menu.Items.Add(new ToolStripSeparator());
                menu.Items.Add("Exit monitor", null, Ui.G("tray: exit", (s, a) => ExitRequested()));
                _icon = new NotifyIcon { Icon = IconFactory.ForState(3), Text = "AVDSaPM - starting", ContextMenuStrip = menu, Visible = true };
                _icon.DoubleClick += Ui.G("tray: open", (s, a) => ShowForm());
                _icon.BalloonTipClicked += Ui.G("tray: open", (s, a) => ShowForm());
                _timer.Tick += (s, a) => Tick();
                _timer.Start();
                _e.Alerts.Raised += OnAlert;
                _showHandler = () => _sync.Post(_ => ShowForm(), null);
                Program.ShowRequested += _showHandler;
            }
            catch
            {
                try { Dispose(); } catch { }
                throw;
            }
            AgentStatus.UiState = "running";
            // Open the window once the message loop runs, so a failure goes through the normal UI recovery.
            if (showWindow) _sync.Post(_ => ShowForm(), null);
        }

        /// <summary>Shows the main window, creating it if needed. False if it could not be created (the UI is then rebuilt).</summary>
        public bool ShowForm()
        {
            Program.UiWantVisible = true;
            try
            {
                if (_form == null || _form.IsDisposed)
                {
                    _form = new MainForm(_e);
                    _form.ClosedToTray += () =>
                    {
                        Program.UiWantVisible = false;
                        if (_toldAboutTray) return;
                        _toldAboutTray = true;
                        try { _icon.ShowBalloonTip(4000, "AVDSaPM is still monitoring", "Closed to the notification area. Right-click the icon to exit.", ToolTipIcon.Info); } catch { }
                    };
                }
                _form.Show();
                if (_form.WindowState == FormWindowState.Minimized) _form.WindowState = FormWindowState.Normal;
                _form.Activate();
                return true;
            }
            catch (Exception ex)
            {
                // Typically "Error creating window handle" / out of atoms: retrying in this UI instance won't help.
                Log.Error("ui", "main window could not be opened - rebuilding the UI", ex);
                try { if (_form != null) { _form.AllowClose = true; _form.Dispose(); } } catch { }
                _form = null;
                Program.RequestUiRestart("main window could not be opened: " + ex.GetType().Name + ": " + ex.Message);
                return false;
            }
        }

        public bool FormVisible { get { try { return _form != null && !_form.IsDisposed && _form.Visible; } catch { return false; } } }

        private void Tick()
        {
            try
            {
                var worst = _e.Alerts.Worst();
                int level = _e.State.System == null ? 3 : worst == AlertSeverity.Critical ? 2 : worst == AlertSeverity.Warning ? 1 : 0;
                if (level != _level) { _level = level; _icon.Icon = IconFactory.ForState(level); }
                var s = _e.State.System; var a = _e.State.Atoms;
                string tip = s == null ? "AVDSaPM - starting" :
                    $"AVDSaPM  CPU {s.CpuPct:0}%  Commit {s.CommitPct:0}%" + (a != null ? $"\nAtoms G {a.GlobalPct:0}% U {a.UserPct:0}%" : "") + $"\n{_e.Alerts.Active().Count} active alert(s)";
                _icon.Text = tip.Length > 63 ? tip.Substring(0, 63) : tip;
            }
            catch (Exception ex) { Log.Debug("tray", ex.Message); }
        }

        private void OnAlert(Alert a)
        {
            if (a.Severity != AlertSeverity.Critical || !_e.Config.GetBool("Balloons")) return;
            if ((DateTime.UtcNow - _lastBalloon).TotalMinutes < 2) return;
            _lastBalloon = DateTime.UtcNow;
            _sync.Post(_ => { try { _icon.ShowBalloonTip(8000, "AVDSaPM: " + a.Category, a.Message.Length > 200 ? a.Message.Substring(0, 200) + "…" : a.Message, ToolTipIcon.Warning); } catch { } }, null);
        }

        private void ExitRequested()
        {
            var r = MessageBox.Show("Stop monitoring this session?\n\nData collection in this session stops until the next logon" +
                (_e.ServicePresent ? " (the AVDSaPM service keeps collecting system-wide data)." : "."), "AVDSaPM", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
            if (r != DialogResult.Yes) return;
            Program.UserExit();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                // Each step on its own: on a sick desktop any of them can throw, and the rest must still run.
                try { _timer.Dispose(); } catch { }
                try { _e.Alerts.Raised -= OnAlert; } catch { }
                if (_showHandler != null) Program.ShowRequested -= _showHandler;
                try { if (_icon != null) { _icon.Visible = false; _icon.Dispose(); } } catch { }
                try { if (_form != null) { _form.AllowClose = true; _form.Close(); _form.Dispose(); } } catch { }
            }
            base.Dispose(disposing);
        }
    }
}
