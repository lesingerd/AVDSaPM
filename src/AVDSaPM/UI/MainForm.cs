using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows.Forms;
using AVDSaPM.Collectors;
using AVDSaPM.Core;

namespace AVDSaPM.UI
{
    public sealed class MainForm : Form
    {
        private readonly Engine _e;
        private readonly TabControl _tabs = new TabControl { Dock = DockStyle.Fill, Padding = new Point(12, 4) };
        private readonly Dictionary<TabPage, Action> _refresh = new Dictionary<TabPage, Action>();
        private readonly System.Windows.Forms.Timer _timer = new System.Windows.Forms.Timer { Interval = 2000 };
        private readonly Label _status = new Label { AutoSize = false, AutoEllipsis = true, Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft, Font = Theme.Small, ForeColor = Theme.Muted };
        private readonly CheckBox _redact = new CheckBox { Text = "Redact", AutoSize = true, Margin = new Padding(8, 7, 4, 0) };
        public bool AllowClose;

        public MainForm(Engine e)
        {
            _e = e;
            Text = "AVD Stability and Performance Monitor";
            Icon = IconFactory.App;
            StartPosition = FormStartPosition.CenterScreen;
            Size = new Size(Ui.S(1280), Ui.S(860)); MinimumSize = new Size(Ui.S(900), Ui.S(600));
            BackColor = Theme.Back; Font = Theme.Body;

            var top = new TableLayoutPanel { Dock = DockStyle.Top, Height = Ui.S(40), ColumnCount = 2, BackColor = Theme.Card, Padding = new Padding(6, 2, 6, 2) };
            top.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100)); top.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            var buttons = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Dock = DockStyle.Fill };
            buttons.Controls.Add(Btn("Mark issue…", (s, a) => MarkIssue()));
            buttons.Controls.Add(Btn("Capture snapshot", (s, a) => Snapshot("manual")));
            buttons.Controls.Add(Btn("Atom dump", (s, a) => AtomDump()));
            buttons.Controls.Add(Btn("Open data folder", (s, a) => OpenData()));
            buttons.Controls.Add(Btn("Settings file", (s, a) => OpenIni()));
            _redact.Checked = Redactor.Enabled;
            _redact.CheckedChanged += Ui.G("redact", (s, a) => { Redactor.Enabled = _redact.Checked; RefreshAll(); Invalidate(true); });
            buttons.Controls.Add(_redact);
            top.Controls.Add(_status, 0, 0); top.Controls.Add(buttons, 1, 0);

            Controls.Add(_tabs);
            Controls.Add(top);

            BuildOverview(); BuildProcesses(); BuildSessions(); BuildLeaks(); BuildAtoms(); BuildFslogix(); BuildLogons();
            BuildEvents(); BuildAvd(); BuildCounters(); BuildHealth();

            _tabs.SelectedIndexChanged += (s, a) => RefreshCurrent();
            _timer.Tick += (s, a) => { if (Visible && WindowState != FormWindowState.Minimized) RefreshCurrent(); };
            _timer.Start();
            Shown += (s, a) => RefreshCurrent();
        }

        private static Button Btn(string text, EventHandler click)
        {
            var b = new Button { Text = text, AutoSize = true, FlatStyle = FlatStyle.System, Margin = new Padding(3, 3, 3, 0) };
            b.Click += Ui.G(text, click); return b;
        }

        private TabPage AddTab(string title, Control content, Action refresh)
        {
            var p = new TabPage(title) { BackColor = Theme.Back, Padding = new Padding(4) };
            p.Controls.Add(content);
            _tabs.TabPages.Add(p);
            _refresh[p] = () => Ui.Guard(title + " tab", refresh);
            return p;
        }

        /// <summary>Called from the timer, tab changes, Shown and filters: never throws (see <see cref="Ui.Guard"/>).</summary>
        public void RefreshCurrent()
        {
            if (IsDisposed) return;
            Ui.Guard("status line", UpdateStatus);
            Ui.Guard("refresh", () => { if (_tabs.SelectedTab != null && _refresh.TryGetValue(_tabs.SelectedTab, out var r)) r(); });
        }

        private void RefreshAll() { Ui.Guard("status line", UpdateStatus); foreach (var r in _refresh.Values) r(); }

        public IEnumerable<TabPage> Pages => _tabs.TabPages.Cast<TabPage>();
        public void Select(TabPage p) { _tabs.SelectedTab = p; RefreshCurrent(); }

        private void UpdateStatus()
        {
            if (Program.SimulateUiError) throw new NullReferenceException("simulated UI error (--simulate-ui-errors)");
            var sinks = _e.Store?.Sinks.ToList() ?? new List<Sink>();
            var local = sinks.FirstOrDefault(s => !s.IsShare); var share = sinks.FirstOrDefault(s => s.IsShare);
            string role = _e.Role == Role.Agent ? "Agent (session " + _e.SessionId + ")" + (_e.ServicePresent ? " + service" : " - service not detected") : _e.Role.ToString();
            var plat = _e.State.Platform;
            string where = plat == null ? "" : "  |  " + plat.LabelWithConfidence + (!string.IsNullOrEmpty(plat.PhysicalHost) && plat.Kind != PlatformKind.AzureVm ? " on " + plat.PhysicalHost : "");
            _status.Text = Redactor.Apply($"{Environment.MachineName}{where}  |  {role}  |  Data: {local?.Root ?? "MEMORY ONLY"} [{local?.State}]  |  Share: " +
                (share == null ? "not configured" : $"{share.Root} [{share.State}]") + $"  |  v{_e.Version}  up {(DateTime.UtcNow - _e.StartedUtc).TotalHours:0.0}h");
        }

        // ------------------------------------------------------------------ Overview
        private readonly Dictionary<string, MetricCard> _cards = new Dictionary<string, MetricCard>();
        private Grid _alerts;

        private void BuildOverview()
        {
            var flow = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoScroll = true, BackColor = Theme.Back, Padding = new Padding(2) };
            void card(string key, string title, string series, double fixedMax = double.NaN)
            {
                var c = new MetricCard { Title = title, FixedMax = fixedMax };
                if (series != null) c.Series = _e.History.Get(series);
                _cards[key] = c; flow.Controls.Add(c);
            }
            card("cpu", "CPU", "cpu", 100); card("mem", "Available memory", "availMB"); card("commit", "Commit charge", "commitPct", 100);
            card("paged", "Paged pool", "pagedMB"); card("nonpaged", "Nonpaged pool", "nonPagedMB"); card("handles", "System handles", "handles");
            card("gatoms", "Global atoms (session)", "atomsGlobal", AtomCollector.Capacity); card("uatoms", "User atoms (session)", "atomsUser", AtomCollector.Capacity);
            card("disk", "Disk latency (max)", "diskLatencyMs"); card("smb", "SMB / FSLogix storage latency", "smbLatencyMs"); card("probe", "Storage connect (TCP)", "storageConnectMs");
            card("rtt", "RDP round-trip", "rdpRttMs"); card("input", "User input delay (max)", "inputDelayMs"); card("tcp", "TCP ephemeral ports", "tcpEphemeral");
            card("sessions", "Sessions", null); card("fslogix", "FSLogix", null);

            _alerts = new Grid(("Severity", typeof(string)), ("Category", typeof(string)), ("Alert", typeof(string)), ("Since", typeof(DateTime)), ("Count", typeof(int)));
            _alerts.Widths(80, 120, -300, 130, 60);
            _alerts.RowColor = r => r.Cells["Severity"].Value as string == "Critical" ? Theme.Crit : r.Cells["Severity"].Value as string == "Warning" ? Theme.Warn : (Color?)null;
            var split = Ui.Split(flow, Ui.Titled("Active alerts", _alerts), Orientation.Horizontal, 500);
            AddTab("Overview", split, RefreshOverview);
        }

        private void Set(string key, string value, string sub, AlertSeverity lvl, bool known = true)
        {
            var c = _cards[key]; c.ValueText = value; c.Sub = sub; c.Level = lvl; c.Unknown = !known; c.Invalidate();
        }

        private void RefreshOverview()
        {
            var st = _e.State; var s = st.System; var cfg = _e.Config;
            if (s != null)
            {
                Set("cpu", $"{s.CpuPct:0}%", $"kernel {s.KernelPct:0}%  ·  {s.Cpus} cores  ·  up {s.UptimeHours:0.0} h", s.CpuPct > 90 ? AlertSeverity.Critical : s.CpuPct > 75 ? AlertSeverity.Warning : AlertSeverity.Info);
                Set("mem", $"{s.AvailPhysMB / 1024:0.0} GB", $"of {s.TotalPhysMB / 1024:0.0} GB  ·  load {s.MemLoad}%", s.AvailPhysMB < cfg.GetInt("AvailableMBWarn") ? AlertSeverity.Warning : AlertSeverity.Info);
                var tte = st.Leaks?.Trends.FirstOrDefault(t => t.Metric == "Commit charge");
                Set("commit", $"{s.CommitPct:0}%", $"{s.CommitMB / 1024:0.0} / {s.CommitLimitMB / 1024:0.0} GB" + (tte != null && !double.IsNaN(tte.HoursToLimit) ? $"  ·  full in {tte.HoursToLimit:0.0} h" : ""),
                    s.CommitPct >= cfg.GetInt("CommitCritPct") ? AlertSeverity.Critical : s.CommitPct >= cfg.GetInt("CommitWarnPct") ? AlertSeverity.Warning : AlertSeverity.Info);
                Set("paged", $"{s.PagedMB:0} MB", Trend("Paged pool"), AlertSeverity.Info);
                Set("nonpaged", $"{s.NonPagedMB:0} MB", Trend("Nonpaged pool"), AlertSeverity.Info);
                Set("handles", $"{s.Handles:N0}", $"{s.Threads:N0} threads  ·  {s.Processes} processes", AlertSeverity.Info);
            }
            var a = st.Atoms;
            if (a != null)
            {
                Set("gatoms", $"{a.Global:N0}", $"{a.GlobalPct:0.0}% of 16 384  ·  {Trend("Global atoms")}", Lvl(a.GlobalPct, cfg.GetInt("AtomWarnPct"), cfg.GetInt("AtomCritPct")));
                Set("uatoms", $"{a.User:N0}", $"{a.UserPct:0.0}% of 16 384  ·  {Trend("User atoms (RWM/class/clipboard)")}", Lvl(a.UserPct, cfg.GetInt("AtomWarnPct"), cfg.GetInt("AtomCritPct")));
            }
            else { Set("gatoms", "n/a", "visible only inside a user session", AlertSeverity.Info, false); Set("uatoms", "n/a", "visible only inside a user session", AlertSeverity.Info, false); }
            var c = st.Counters;
            if (c != null)
            {
                Set("disk", Ms(c.DiskLatencyMaxMs), c.DiskLatencyWorst, Lvl(c.DiskLatencyMaxMs, cfg.GetInt("DiskLatencyWarnMs"), cfg.GetInt("DiskLatencyWarnMs") * 4), !double.IsNaN(c.DiskLatencyMaxMs));
                Set("smb", Ms(c.SmbLatencyMaxMs), double.IsNaN(c.SmbLatencyMaxMs) ? "no SMB client share activity" : c.SmbLatencyWorst, Lvl(c.SmbLatencyMaxMs, cfg.GetInt("SmbLatencyWarnMs"), cfg.GetInt("SmbLatencyWarnMs") * 4), !double.IsNaN(c.SmbLatencyMaxMs));
                Set("rtt", Ms(c.RdpRttMs), double.IsNaN(c.RdpRttMs) ? "no RemoteFX network data (not an RDP session?)" : "max of TCP/UDP RTT across sessions", Lvl(c.RdpRttMs, cfg.GetInt("RdpRttWarnMs"), cfg.GetInt("RdpRttWarnMs") * 2.5), !double.IsNaN(c.RdpRttMs));
                Set("input", Ms(c.InputDelayMaxMs), double.IsNaN(c.InputDelayMaxMs) ? "counter not available" : "worst session, last interval", Lvl(c.InputDelayMaxMs, cfg.GetInt("InputDelayWarnMs"), cfg.GetInt("InputDelayWarnMs") * 4), !double.IsNaN(c.InputDelayMaxMs));
            }
            var prAll = st.StorageProbes?.Results ?? new List<ProbeResult>();
            var pr = prAll.Where(r => !r.Target.IsAvd).ToList();
            if (pr.Count > 0)
            {
                var bad = pr.Count(r => !r.Ok);
                var worst = pr.Where(r => r.Ok).Select(r => r.ConnectMs).DefaultIfEmpty(double.NaN).Max();
                Set("probe", bad > 0 ? $"{bad} failing" : Ms(worst), $"{pr.Count} target(s): " + string.Join(", ", pr.Select(r => r.Target.Host).Distinct().Take(2)), bad > 0 ? AlertSeverity.Critical : AlertSeverity.Info);
            }
            else Set("probe", "-", "no FSLogix / share targets configured", AlertSeverity.Info, false);
            var tcp = st.Tcp;
            if (tcp != null) Set("tcp", $"{tcp.Ephemeral:N0}", $"of {tcp.EphemeralCapacity:N0}  ·  {tcp.Established} est  ·  {tcp.CloseWait} close_wait", Lvl(tcp.Ephemeral * 100.0 / tcp.EphemeralCapacity, 60, 85));
            var ses = st.Sessions;
            Set("sessions", $"{ses.Count(x => x.State == "Active")} active", $"{ses.Count(x => x.State == "Disconnected")} disconnected  ·  {ses.Count(x => !string.IsNullOrEmpty(x.User))} with users", AlertSeverity.Info);
            var f = st.Fslogix;
            if (f != null)
            {
                int fails = f.Checks.Count(x => x.Status == "FAIL"), warns = f.Checks.Count(x => x.Status == "WARN");
                Set("fslogix", f.Installed ? (fails > 0 ? $"{fails} failing" : warns > 0 ? $"{warns} warning" : "Healthy") : "Not installed",
                    f.Installed ? $"v{f.Version}  ·  {f.ErrorsLastHour} log errors/h  ·  {f.Sessions.Count} session(s)" : "",
                    fails > 0 ? AlertSeverity.Critical : warns > 0 || f.ErrorsLastHour > 0 ? AlertSeverity.Warning : AlertSeverity.Info, f.Installed);
            }
            _alerts.SetRows(_e.Alerts.Active().Select(x => (x.Key, new object[] { x.Severity.ToString(), x.Category, x.Message, x.FirstUtc.ToLocalTime(), x.Count })));
        }

        private string Trend(string metric)
        {
            var t = _e.State.Leaks?.Trends.FirstOrDefault(x => x.Metric == metric);
            if (t == null) return "trend after ~20 min";
            return $"{(t.SlopePerHour >= 0 ? "+" : "")}{t.SlopePerHour:0.#}/h" + (!double.IsNaN(t.HoursToLimit) ? $"  ·  full in {t.HoursToLimit:0.0} h" : "");
        }

        private static string Ms(double v) => double.IsNaN(v) ? "-" : $"{v:0} ms";
        private static AlertSeverity Lvl(double v, double w, double c) => double.IsNaN(v) ? AlertSeverity.Info : v >= c ? AlertSeverity.Critical : v >= w ? AlertSeverity.Warning : AlertSeverity.Info;

        // ------------------------------------------------------------------ Processes
        private Grid _procs; private TextBox _procFilter; private CheckBox _procMine;

        private void BuildProcesses()
        {
            _procs = new Grid(("Name", typeof(string)), ("PID", typeof(int)), ("Session", typeof(int)), ("CPU %", typeof(double)), ("Private MB", typeof(double)),
                ("WS MB", typeof(double)), ("Handles", typeof(int)), ("Threads", typeof(int)), ("GDI", typeof(int)), ("USER", typeof(int)),
                ("Read KB/s", typeof(double)), ("Write KB/s", typeof(double)), ("Started", typeof(DateTime)), ("Services", typeof(string)));
            _procs.Widths(200, 60, 60, 60, 80, 80, 70, 60, 55, 55, 75, 75, 130, -150);
            _procs.Sort("[CPU %]", true);
            _procFilter = new TextBox { Width = 220 }; _procMine = new CheckBox { Text = "This session only", AutoSize = true, Margin = new Padding(10, 5, 0, 0) };
            var bar = new FlowLayoutPanel { Dock = DockStyle.Top, Height = Ui.S(32) };
            bar.Controls.Add(new Label { Text = "Filter:", AutoSize = true, Margin = new Padding(2, 7, 2, 0) }); bar.Controls.Add(_procFilter); bar.Controls.Add(_procMine);
            bar.Controls.Add(new Label { Text = "GDI/USER are -1 where access is denied (other users' processes when not elevated).", AutoSize = true, ForeColor = Theme.Muted, Margin = new Padding(16, 7, 0, 0) });
            var p = new Panel { Dock = DockStyle.Fill }; p.Controls.Add(_procs); p.Controls.Add(bar);
            _procFilter.TextChanged += (s, a) => RefreshCurrent(); _procMine.CheckedChanged += (s, a) => RefreshCurrent();
            AddTab("Processes", p, () =>
            {
                var all = _e.State.Processes?.All.Where(x => x.Pid != 0).ToList(); if (all == null) return;
                string f = _procFilter.Text.Trim();
                _procs.SetRows(all.Where(x => (!_procMine.Checked || x.SessionId == _e.SessionId) && (f.Length == 0 || x.Name.IndexOf(f, StringComparison.OrdinalIgnoreCase) >= 0 || (x.Services ?? "").IndexOf(f, StringComparison.OrdinalIgnoreCase) >= 0 || x.Pid.ToString() == f))
                    .Select(x => (x.Key, new object[] { x.Name, x.Pid, x.SessionId, Math.Round(x.CpuPct, 1), Math.Round(x.PrivateMB, 1), Math.Round(x.WorkingSetMB, 1), x.Handles, x.Threads, x.Gdi, x.User,
                        Math.Round(x.ReadKBs, 1), Math.Round(x.WriteKBs, 1), x.CreateTime > 0 ? (object)x.Started : null, x.Services })));
            });
        }

        // ------------------------------------------------------------------ Sessions
        private Grid _sessions, _rdp;
        private void BuildSessions()
        {
            _sessions = new Grid(("ID", typeof(int)), ("State", typeof(string)), ("User", typeof(string)), ("Client", typeof(string)), ("Client IP", typeof(string)),
                ("Client build", typeof(int)), ("Display", typeof(string)), ("Logon", typeof(DateTime)), ("Idle min", typeof(double)), ("Procs", typeof(int)),
                ("CPU %", typeof(double)), ("Private MB", typeof(double)), ("Handles", typeof(int)), ("GDI", typeof(int)), ("USER", typeof(int)));
            _sessions.Widths(40, 90, 180, 130, 110, 80, 110, 130, 60, 50, 55, 80, 70, 60, 60);
            _rdp = new Grid(("Category", typeof(string)), ("Instance", typeof(string)), ("Counter", typeof(string)), ("Value", typeof(double)));
            _rdp.Widths(200, 200, -250, 100);
            AddTab("Sessions & RDP", Ui.Split(Ui.Titled("Sessions (WTS)", _sessions), Ui.Titled("RDP transport, graphics and input delay counters", _rdp), Orientation.Horizontal, 260), () =>
            {
                var agg = _e.State.Processes?.Sessions.ToDictionary(x => x.SessionId) ?? new Dictionary<int, SessionAggregate>();
                _sessions.SetRows(_e.State.Sessions.Select(s =>
                {
                    agg.TryGetValue(s.SessionId, out var a);
                    return (s.SessionId.ToString(), new object[] { s.SessionId, s.State, s.Account, s.ClientName, s.ClientAddress, s.ClientBuild, s.ClientDisplay, s.LogonTime,
                        Ui.N(s.IdleMinutes), a?.Processes, a == null ? null : Ui.N(a.CpuPct), a == null ? null : Ui.N(a.PrivateMB), a?.Handles, a?.Gdi, a?.User });
                }));
                var vals = _e.State.Counters?.Values.Where(v => v.Category.StartsWith("RemoteFX") || v.Category.StartsWith("User Input Delay") || v.Category == "Terminal Services") ?? Enumerable.Empty<CounterValue>();
                _rdp.SetRows(vals.Select(v => (v.Category + "|" + v.Instance + "|" + v.Counter, new object[] { v.Category, v.Instance, v.Counter, Math.Round(v.Value, 2) })));
            });
        }

        // ------------------------------------------------------------------ Leaks
        private Grid _suspects, _trends, _pools;
        private void BuildLeaks()
        {
            _suspects = new Grid(("Process", typeof(string)), ("PID", typeof(int)), ("Session", typeof(int)), ("Metric", typeof(string)), ("Start", typeof(double)),
                ("Current", typeof(double)), ("Growth /hour", typeof(double)), ("R²", typeof(double)), ("Minutes", typeof(double)));
            _suspects.Widths(200, 60, 60, 90, 80, 80, 100, 60, 70);
            _trends = new Grid(("Metric", typeof(string)), ("Current", typeof(double)), ("Limit", typeof(double)), ("Change /hour", typeof(double)), ("R²", typeof(double)), ("Hours to limit", typeof(double)));
            _trends.Widths(240, 100, 100, 100, 60, 110);
            _pools = new Grid(("Tag", typeof(string)), ("Paged MB", typeof(double)), ("Nonpaged MB", typeof(double)), ("Δ paged MB", typeof(double)), ("Δ nonpaged MB", typeof(double)));
            _pools.Widths(80, 90, 100, 90, 100);
            _pools.Sort("[Paged MB]", true);
            var right = Ui.Split(Ui.Titled("System trends (last 60 min, least squares) - time to exhaustion", _trends), Ui.Titled("Kernel pool tags (service/admin only; Δ = last ~60 min)", _pools), Orientation.Horizontal, 260);
            AddTab("Leaks & Trends", Ui.Split(Ui.Titled("Processes with sustained growth (≥15 min, R² ≥ 0.8)", _suspects), right, Orientation.Vertical, -60), () =>
            {
                var l = _e.State.Leaks;
                if (l != null)
                {
                    _suspects.SetRows(l.Suspects.Select(s => (s.Key + s.Metric, new object[] { s.Name, s.Pid, s.SessionId, s.Metric, Ui.N(s.Start), Ui.N(s.Current), Ui.N(s.SlopePerHour), Math.Round(s.R2, 2), Ui.N(s.Minutes) })));
                    _trends.SetRows(l.Trends.Select(t => (t.Metric, new object[] { t.Metric + (t.Unit.Length > 0 ? " (" + t.Unit + ")" : ""), Ui.N(t.Current), t.Limit > 0 ? Ui.N(t.Limit) : null, Ui.N(t.SlopePerHour), Math.Round(t.R2, 2), Ui.N(t.HoursToLimit) })));
                }
                var p = _e.State.Pools;
                if (p != null) _pools.SetRows(p.TopPaged.Concat(p.TopNonPaged).Concat(p.TopGrowth).GroupBy(t => t.Tag).Select(g => g.First())
                    .Select(t => (t.Tag, new object[] { t.Tag, Ui.N(t.PagedMB), Ui.N(t.NonPagedMB), Ui.N(t.PagedDeltaMB), Ui.N(t.NonPagedDeltaMB) })));
            });
        }

        // ------------------------------------------------------------------ Atoms
        private Grid _gAtoms, _uAtoms; private MetricCard _gCard, _uCard; private Label _atomNote;
        private void BuildAtoms()
        {
            _gCard = new MetricCard { Title = "Global atom table (GlobalAddAtom / DDE)", Series = _e.History.Get("atomsGlobal"), FixedMax = AtomCollector.Capacity, Size = new Size(Ui.S(420), Ui.S(130)) };
            _uCard = new MetricCard { Title = "User atom table (RegisterWindowMessage / RegisterClass / ClipboardFormat)", Series = _e.History.Get("atomsUser"), FixedMax = AtomCollector.Capacity, Size = new Size(Ui.S(420), Ui.S(130)) };
            _atomNote = new Label { AutoSize = false, Width = Ui.S(380), Height = Ui.S(130), ForeColor = Theme.Muted, Font = Theme.Small, Margin = new Padding(10, 6, 6, 6),
                Text = "String atoms live in 0xC000-0xFFFF (16 384 slots). When a table fills, window classes, window messages and clipboard formats can no longer be registered: apps fail to start or draw, menus break, and the session stays unstable until reboot. Patterns replace digits/hex with # so a leaking app shows as one large group." };
            var flow = new FlowLayoutPanel { Dock = DockStyle.Top, Height = Ui.S(145) };
            flow.Controls.Add(_gCard); flow.Controls.Add(_uCard); flow.Controls.Add(_atomNote);
            _gAtoms = new Grid(("Pattern", typeof(string)), ("Count", typeof(int)), ("Example", typeof(string))); _gAtoms.Widths(-200, 70, -200); _gAtoms.Sort("Count", true);
            _uAtoms = new Grid(("Pattern", typeof(string)), ("Count", typeof(int)), ("Example", typeof(string))); _uAtoms.Widths(-200, 70, -200); _uAtoms.Sort("Count", true);
            var p = new Panel { Dock = DockStyle.Fill };
            p.Controls.Add(Ui.Split(Ui.Titled("Global atoms by pattern", _gAtoms), Ui.Titled("User atoms by pattern", _uAtoms), Orientation.Vertical, -55));
            p.Controls.Add(flow);
            AddTab("Atoms", p, () =>
            {
                var a = _e.State.Atoms;
                if (a == null) { _gCard.ValueText = _uCard.ValueText = "n/a"; _gCard.Sub = _uCard.Sub = "Atom tables are per session - run the agent inside the user session"; _gCard.Invalidate(); _uCard.Invalidate(); return; }
                _gCard.ValueText = $"{a.Global:N0} ({a.GlobalPct:0.0}%)"; _gCard.Sub = $"scan {a.ScanMs:0} ms  ·  session {a.SessionId}  ·  {Trend("Global atoms")}";
                _uCard.ValueText = $"{a.User:N0} ({a.UserPct:0.0}%)"; _uCard.Sub = $"{Trend("User atoms (RWM/class/clipboard)")}";
                int w = _e.Config.GetInt("AtomWarnPct"), c = _e.Config.GetInt("AtomCritPct");
                _gCard.Level = Lvl(a.GlobalPct, w, c); _uCard.Level = Lvl(a.UserPct, w, c); _gCard.Unknown = _uCard.Unknown = false;
                _gCard.Invalidate(); _uCard.Invalidate();
                _gAtoms.SetRows(a.GlobalTop.Select(x => (x.Pattern, new object[] { x.Pattern, x.Count, x.Example })));
                _uAtoms.SetRows(a.UserTop.Select(x => (x.Pattern, new object[] { x.Pattern, x.Count, x.Example })));
            });
        }

        // ------------------------------------------------------------------ FSLogix
        private Grid _fChecks, _fSessions, _fConfig, _fProbes, _fGroups; private TextBox _fProblems, _fTail, _fGroupDetail;
        private List<FslLogGroup> _fGroupList = new List<FslLogGroup>();
        private void BuildFslogix()
        {
            _fChecks = new Grid(("Status", typeof(string)), ("Check", typeof(string)), ("Detail", typeof(string))); _fChecks.Widths(60, 260, -300);
            _fChecks.RowColor = r => Theme.ForStatus(r.Cells["Status"].Value as string);
            _fSessions = new Grid(("Type", typeof(string)), ("User", typeof(string)), ("SID", typeof(string)), ("Value", typeof(string)), ("Data", typeof(string))); _fSessions.Widths(60, 160, 260, 220, -250);
            _fConfig = new Grid(("Key", typeof(string)), ("Name", typeof(string)), ("Value", typeof(string))); _fConfig.Widths(320, 220, -300);
            _fProbes = new Grid(("Source", typeof(string)), ("Host", typeof(string)), ("Port", typeof(int)), ("OK", typeof(string)), ("Connect ms", typeof(double)), ("Result", typeof(string)));
            _fProbes.Widths(180, 260, 50, 40, 80, -300);
            _fProbes.RowColor = r => r.Cells["OK"].Value as string == "no" ? Theme.Crit : (Color?)null;
            _fProblems = Ui.ReadOnlyText(); _fTail = Ui.ReadOnlyText(); _fGroupDetail = Ui.ReadOnlyText();
            _fGroups = new Grid(("Assessment", typeof(string)), ("Level", typeof(string)), ("Area", typeof(string)), ("Count", typeof(int)), ("Since start", typeof(int)),
                ("First", typeof(DateTime)), ("Last", typeof(DateTime)), ("Code", typeof(string)), ("Message (variable parts as # / <path> / <sid>)", typeof(string)), ("Rank", typeof(int)));
            _fGroups.Widths(80, 55, 140, 60, 75, 135, 135, 190, -400, 10);
            _fGroups.Hide("Rank");
            _fGroups.Sort("Rank DESC, Last", true);
            _fGroups.RowColor = r =>
            {
                var a = r.Cells["Assessment"].Value as string;
                return a == "critical" ? Theme.Crit : a == "notable" ? Theme.Warn : a == "benign" ? Theme.Muted : (Color?)null;
            };
            _fGroups.SelectionChanged += Ui.G("FSLogix log selection", (s, a) => ShowGroupDetail());
            var grouped = Ui.Split(_fGroups, _fGroupDetail, Orientation.Horizontal, -62);
            var inner = new TabControl { Dock = DockStyle.Fill };
            foreach (var (t, c) in new (string, Control)[] { ("Health checks", _fChecks), ("Sessions", _fSessions), ("Configuration", _fConfig), ("Storage reachability", _fProbes), ("Log errors / warnings", grouped), ("Raw errors / warnings", _fProblems), ("Log tail", _fTail) })
            { var tp = new TabPage(t) { BackColor = Theme.Back }; tp.Controls.Add(c); inner.TabPages.Add(tp); }
            AddTab("FSLogix", inner, () =>
            {
                var f = _e.State.Fslogix; if (f == null) return;
                _fChecks.SetRows(f.Checks.Select((c, i) => (i + c.Name, new object[] { c.Status, c.Name, c.Detail })));
                _fSessions.SetRows(f.Sessions.SelectMany(s => s.Values.Select(v => (s.Kind + s.Sid + v.Path + v.Name, new object[] { s.Kind, s.User, s.Sid, (v.Path.Length > 0 && v.Path.EndsWith(s.Sid) ? "" : v.Path.Substring(v.Path.LastIndexOf('\\') + 1) + "\\") + v.Name, v.Value }))));
                _fConfig.SetRows(f.Config.Select(c => (c.Path + "|" + c.Name, new object[] { c.Path, c.Name, c.Value })));
                var pr = _e.State.StorageProbes;
                if (pr != null) _fProbes.SetRows(pr.Results.Where(r => !r.Target.IsAvd).Select(r => (r.Target.Source + r.Target.Raw, new object[] { r.Target.Source, r.Target.Host, r.Target.Port, r.Ok ? "yes" : "no", Ui.N(r.ConnectMs), r.Summary })));
                SetText(_fProblems, string.Join(Environment.NewLine, Enumerable.Reverse(f.RecentProblems)));
                SetText(_fTail, string.Join(Environment.NewLine, f.Tail.Skip(Math.Max(0, f.Tail.Count - 300))));
                _fGroupList = f.LogGroups;
                _fGroups.SetRows(f.LogGroups.Select(g => (g.Key, new object[] { AssessmentText(g.Assessment), g.Level, g.Area, g.Count, g.CountSinceStart,
                    (object)g.First, (object)g.Last, (g.Code + "  " + g.CodeText).Trim(), g.Pattern, g.Rank })));
                Ui.Guard("FSLogix log detail", ShowGroupDetail);
            });
        }

        private static IEnumerable<string> Wrap(string s, int width)
        {
            var line = new System.Text.StringBuilder();
            foreach (var w in s.Split(' '))
            {
                if (line.Length > 0 && line.Length + 1 + w.Length > width) { yield return line.ToString(); line.Clear().Append("  "); }
                if (line.Length > 0 && line.ToString() != "  ") line.Append(' ');
                line.Append(w);
            }
            if (line.Length > 0) yield return line.ToString();
        }

        public static string PidName(int pid, DateTime? at) => ProcessNameCache.NameOf(pid, at) ?? "(not seen by AVDSaPM - short-lived, or before it started)";

        private static string AssessmentText(FslAssessment a) => a == FslAssessment.Unknown ? "" : a.ToString().ToLowerInvariant();

        private void ShowGroupDetail()
        {
            var g = _fGroupList.FirstOrDefault(x => x.Key == _fGroups.SelectedKey);
            if (g == null) { SetText(_fGroupDetail, _fGroupList.Count == 0 ? "No FSLogix ERROR / WARN lines seen." : "Select a message to see what it means, the pids it names and the latest lines."); return; }
            SetText(_fGroupDetail, FslGroupDetail(g));
        }

        /// <summary>Plain-text explanation of one FSLogix message group (UI detail pane and snapshot report).</summary>
        public static string FslGroupDetail(FslLogGroup g)
        {
            var sb = new System.Text.StringBuilder();
            sb.AppendLine($"{g.Area}  {g.Level}{(g.Code.Length > 0 ? "  code " + g.Code : "")}{(g.CodeText.Length > 0 ? " = " + g.CodeText : "")}");
            sb.AppendLine($"{g.Count} line(s), {g.CountSinceStart} since AVDSaPM started" + (g.First.HasValue ? $", {g.First:yyyy-MM-dd HH:mm:ss} .. {g.Last:yyyy-MM-dd HH:mm:ss}" : ""));
            if (g.Hint.Length > 0) { sb.AppendLine(); foreach (var l in Wrap($"[{AssessmentText(g.Assessment)}] {g.Hint}", 110)) sb.AppendLine(l); }
            if (g.Pids.Count > 0)
            {
                sb.AppendLine().AppendLine("Process ids in these lines:");
                foreach (var grp in g.Pids.GroupBy(p => p.pid).Reverse().Take(20))
                {
                    var at = grp.Last().at;
                    sb.AppendLine($"  pid {grp.Key,-7} {(at.HasValue ? at.Value.ToString("HH:mm:ss") : "")}  {PidName(grp.Key, at)}");
                }
            }
            sb.AppendLine().AppendLine("Latest lines:");
            foreach (var l in Enumerable.Reverse(g.Recent)) sb.AppendLine("  " + l);
            return sb.ToString();
        }

        private static void SetText(TextBox t, string s)
        {
            s = Redactor.Apply(s ?? "");
            if (t.Text != s) t.Text = s;
        }

        // ------------------------------------------------------------------ Logons
        private Grid _traces, _evLogons, _timeline; private TextBox _traceDetail; private DateTime _lastLogonLoad = DateTime.MinValue;
        private void BuildLogons()
        {
            _traces = new Grid(("Start", typeof(DateTime)), ("Session", typeof(int)), ("User", typeof(string)), ("Trigger", typeof(string)), ("Black screen", typeof(string)),
                ("Milestones (seconds from detection)", typeof(string)), ("Flags", typeof(string)), ("Evidence file", typeof(string)));
            _traces.Widths(130, 55, 160, 120, 80, -400, 250, 200);
            _traces.RowColor = r => r.Cells["Black screen"].Value as string == "YES" ? Theme.Crit : (Color?)null;
            _traceDetail = Ui.ReadOnlyText();
            _evLogons = new Grid(("Time", typeof(DateTime)), ("Kind", typeof(string)), ("Session", typeof(int)), ("User", typeof(string)), ("Address", typeof(string)));
            _evLogons.Widths(130, 70, 55, 160, 110);
            _timeline = new Grid(("Offset s", typeof(double)), ("Gap s", typeof(double)), ("Source", typeof(string)), ("Event", typeof(string)), ("Level", typeof(string)), ("Message", typeof(string)));
            _timeline.Widths(70, 60, 190, 230, 70, -400);
            _timeline.RowColor = r => r.Cells["Gap s"].Value is double g && g >= 10 ? Theme.Warn : r.Cells["Level"].Value as string == "Error" ? Theme.Crit : (Color?)null;
            _traces.SelectionChanged += Ui.G("logon trace selection", (s, a) => SetText(_traceDetail, _traces.CurrentRow?.Cells["Milestones (seconds from detection)"].Value + Environment.NewLine + _traces.CurrentRow?.Cells["Flags"].Value));
            _evLogons.SelectionChanged += Ui.G("logon selection", (s, a) => LoadTimeline());
            var refresh = Btn("Reload from event log", (s, a) => { _lastLogonLoad = DateTime.MinValue; LoadLogons(); });
            var bar = new FlowLayoutPanel { Dock = DockStyle.Top, Height = Ui.S(34) }; bar.Controls.Add(refresh);
            bar.Controls.Add(new Label { AutoSize = true, ForeColor = Theme.Muted, Margin = new Padding(10, 8, 0, 0), Text = "Select a logon to rebuild its timeline from event logs (−2 min … +10 min). Gaps ≥ 10 s are highlighted." });
            var evPanel = new Panel { Dock = DockStyle.Fill };
            evPanel.Controls.Add(Ui.Split(Ui.Titled("Logons / reconnects (LSM 21/25, last 3 days)", _evLogons), Ui.Titled("Timeline", _timeline), Orientation.Vertical, -40));
            evPanel.Controls.Add(bar);
            var inner = new TabControl { Dock = DockStyle.Fill };
            var t1 = new TabPage("Traced by service (1 s sampling)") { BackColor = Theme.Back };
            t1.Controls.Add(Ui.Split(_traces, _traceDetail, Orientation.Horizontal, 380));
            var t2 = new TabPage("Reconstructed from event logs") { BackColor = Theme.Back }; t2.Controls.Add(evPanel);
            inner.TabPages.Add(t1); inner.TabPages.Add(t2);
            AddTab("Logons", inner, () =>
            {
                var rows = new List<(string, object[])>();
                foreach (var t in _e.State.Logons.Snapshot())
                    rows.Add((t.Start.Ticks + ":" + t.SessionId, new object[] { t.Start, t.SessionId, t.User, t.Kind, t.BlackScreen ? "YES" : "", string.Join(", ", t.Milestones.OrderBy(m => m.Value).Select(m => $"{m.Key.Replace(".exe", "")} {m.Value:0.0}")), string.Join("; ", t.Flags), t.Evidence }));
                foreach (var t in _e.LogonWatcher?.Active ?? new List<LogonTrace>())
                    rows.Add(("active" + t.SessionId, new object[] { t.Start, t.SessionId, t.User, t.Kind + " (tracing…)", t.BlackScreen ? "YES" : "", string.Join(", ", t.Milestones.OrderBy(m => m.Value).Select(m => $"{m.Key.Replace(".exe", "")} {m.Value:0.0}")), string.Join("; ", t.Flags), t.Evidence }));
                if (_e.Role == Role.Agent || rows.Count == 0)
                    foreach (var r in _diskTraces) rows.Add(("disk" + r.Time.Ticks + r.Session, new object[] { r.Time, r.Session, r.User, r.Trigger, r.BlackScreen ? "YES" : "", r.Milestones, r.Flags, r.Evidence }));
                _traces.SetRows(rows);
                LoadLogons();
            });
        }

        private List<TraceSummaryRow> _diskTraces = new List<TraceSummaryRow>();
        private int _loading;

        private void LoadLogons()
        {
            if ((DateTime.Now - _lastLogonLoad).TotalSeconds < 60 || Interlocked.Exchange(ref _loading, 1) == 1) return;
            _lastLogonLoad = DateTime.Now;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    var logons = LogonTimeline.RecentLogons();
                    var disk = LogonTimeline.LoadTraceSummaries(_e.Store);
                    BeginInvoke((Action)(() =>
                    {
                        _diskTraces = disk;
                        _evLogons.SetRows(logons.Select(l => (l.Time.Ticks + ":" + l.SessionId + l.Id, new object[] { l.Time, l.Kind, l.SessionId, l.User, l.Address })));
                    }));
                }
                catch (Exception ex) { Log.Debug("ui", "logons: " + ex.Message); }
                finally { Interlocked.Exchange(ref _loading, 0); }
            });
        }

        private void LoadTimeline()
        {
            if (!(_evLogons.CurrentRow?.Cells["Time"].Value is DateTime t)) return;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                var items = LogonTimeline.Build(t);
                try
                {
                    BeginInvoke((Action)(() => _timeline.SetRows(items.Select((i, n) => (n.ToString("00000"), new object[] { Math.Round(i.Offset, 1), Math.Round(i.Gap, 1), i.Source, i.Label, i.Level, (i.Message ?? "").Replace("\r", " ").Replace("\n", " ") })))));
                }
                catch { }
            });
        }

        // ------------------------------------------------------------------ Events
        private Grid _events; private TextBox _evFilter; private ComboBox _evLevel;
        private void BuildEvents()
        {
            _events = new Grid(("Time", typeof(DateTime)), ("Level", typeof(string)), ("Log", typeof(string)), ("Provider", typeof(string)), ("ID", typeof(int)), ("Message", typeof(string)));
            _events.Widths(140, 70, 220, 180, 55, -500);
            _events.Sort("Time", true);
            _events.RowColor = r => r.Cells["Level"].Value as string == "Error" || r.Cells["Level"].Value as string == "Critical" ? Theme.Crit : r.Cells["Level"].Value as string == "Warning" ? Theme.Warn : (Color?)null;
            _evFilter = new TextBox { Width = 260 };
            _evLevel = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 130 }; _evLevel.Items.AddRange(new object[] { "All levels", "Warnings+", "Errors+" }); _evLevel.SelectedIndex = 0;
            var bar = new FlowLayoutPanel { Dock = DockStyle.Top, Height = Ui.S(32) };
            bar.Controls.Add(new Label { Text = "Filter:", AutoSize = true, Margin = new Padding(2, 7, 2, 0) }); bar.Controls.Add(_evFilter); bar.Controls.Add(_evLevel);
            var detail = Ui.ReadOnlyText(false); detail.WordWrap = true;
            _events.SelectionChanged += Ui.G("event selection", (s, a) => SetText(detail, _events.CurrentRow?.Cells["Message"].Value as string));
            _evFilter.TextChanged += (s, a) => RefreshCurrent(); _evLevel.SelectedIndexChanged += (s, a) => RefreshCurrent();
            var p = new Panel { Dock = DockStyle.Fill }; p.Controls.Add(Ui.Split(_events, detail, Orientation.Horizontal, 480)); p.Controls.Add(bar);
            AddTab("Events", p, () =>
            {
                string f = _evFilter.Text.Trim(); int lvl = _evLevel.SelectedIndex;
                _events.SetRows(_e.State.Events.Snapshot()
                    .Where(x => lvl == 0 || (lvl == 1 && (x.Level == "Warning" || x.Level == "Error" || x.Level == "Critical")) || (lvl == 2 && (x.Level == "Error" || x.Level == "Critical")))
                    .Where(x => f.Length == 0 || x.Channel.IndexOf(f, StringComparison.OrdinalIgnoreCase) >= 0 || (x.Message ?? "").IndexOf(f, StringComparison.OrdinalIgnoreCase) >= 0 || (x.Provider ?? "").IndexOf(f, StringComparison.OrdinalIgnoreCase) >= 0 || x.Id.ToString() == f)
                    .Take(1500).Select(x => (x.Channel + x.RecordId, new object[] { x.Time, x.Level, x.Short, x.Provider, x.Id, x.Message })));
            });
        }

        // ------------------------------------------------------------------ AVD & Azure
        private Grid _avd;
        private void BuildAvd()
        {
            _avd = new Grid(("Section", typeof(string)), ("Name", typeof(string)), ("Value", typeof(string)));
            _avd.Widths(170, 330, -400);
            AddTab("AVD & Platform", _avd, () =>
            {
                var rows = new List<(string, object[])>();
                void add(string sec, string n, string v) => rows.Add((sec + "|" + n + "|" + rows.Count, new object[] { sec, n, v }));
                var s = _e.State.System; var a = _e.State.Avd; var z = _e.State.Azure; var pl = _e.State.Platform;
                add("Host", "Computer", Environment.MachineName);
                if (a != null) { add("Host", "OS", a.OsCaption + " (" + a.EditionId + ")"); add("Host", "Build", a.OsBuild); }
                if (s != null) { add("Host", "Uptime", $"{s.UptimeHours:0.0} h"); add("Host", "Memory", $"{s.TotalPhysMB / 1024:0.0} GB, {s.Cpus} logical CPUs"); }
                if (pl != null)
                {
                    add("Platform", "Detected", pl.Label + "  ·  " + pl.Confidence);
                    if (pl.Hypervisor.Length > 0) add("Platform", "Hypervisor", pl.Hypervisor);
                    add("Platform", "Firmware", $"{pl.Manufacturer} / {pl.Product}  ·  BIOS {pl.BiosVersion}");
                    if (pl.PhysicalHost.Length > 0) add("Platform", "Physical host", pl.PhysicalHost + (pl.PhysicalHostFqdn.Length > 0 && pl.PhysicalHostFqdn != pl.PhysicalHost ? "  (" + pl.PhysicalHostFqdn + ")" : ""));
                    if (pl.HyperVVmName.Length > 0) add("Platform", "Hyper-V VM name", pl.HyperVVmName);
                    foreach (var kv in pl.Arc) add("Platform", "Arc agent " + kv.Key, kv.Value);
                    foreach (var x in pl.Evidence) add("Platform evidence", "", x);
                    foreach (var x in pl.Notes) add("Platform notes", "", x);
                }
                foreach (var r in (_e.State.StorageProbes?.Results ?? new List<ProbeResult>()).Where(r => r.Target.IsAvd))
                    add("AVD connectivity", r.Target.Source + "  " + r.Target.Host + ":" + r.Target.Port, r.Summary);
                if (z != null)
                {
                    string sec = z.Source.StartsWith("Azure Arc") ? "Azure Arc (HIMDS)" : "Azure (IMDS)";
                    if (!z.IsAzure) add(sec, "Status", z.Error);
                    foreach (var kv in z.Instance) add(sec, kv.Key, kv.Value);
                    if (!z.NotApplicable)
                    {
                        add("Azure scheduled events", "Checked", z.EventsCheckedAt?.ToString("HH:mm:ss") ?? "-");
                        if (z.Events.Count == 0) add("Azure scheduled events", "Pending", "none");
                        foreach (var ev in z.Events) add("Azure scheduled events", ev.Type + " " + ev.Status, $"not before {ev.NotBefore}, {ev.DurationSec}s, {ev.Description}");
                    }
                }
                if (a != null)
                {
                    add("AVD agent", "Registered", a.IsRegistered?.ToString() ?? "unknown (RDInfraAgent key not found)");
                    add("AVD agent", "SxS stacks", string.Join(", ", a.SxsStacks));
                    foreach (var r in a.Agent) add("AVD agent", r.Path.Replace(@"HKLM\SOFTWARE\Microsoft\", "") + "\\" + r.Name, r.Value);
                    foreach (var r in a.Rds) add("RDS configuration", r.Path.Replace(@"HKLM\SYSTEM\CurrentControlSet\Control\", "").Replace(@"HKLM\SOFTWARE\Policies\Microsoft\Windows NT\", "Policy ") + "\\" + r.Name, r.Value);
                    foreach (var r in a.Limits) add("Resource limits", r.Name, r.Value);
                    foreach (var x in a.Software) add("Software", x.Name, x.Version + "  " + x.Publisher);
                }
                foreach (var x in _e.State.Services?.Relevant.OrderBy(x => x.Name) ?? Enumerable.Empty<SvcInfo>())
                    add("Services", x.Name + (x.IsDriver ? " (driver)" : ""), $"{x.State}  ·  {x.StartType}  ·  pid {x.Pid}  ·  {x.Display}");
                _avd.SetRows(rows);
            });
        }

        // ------------------------------------------------------------------ Counters
        private Grid _counters; private TextBox _cFilter;
        private void BuildCounters()
        {
            _counters = new Grid(("Category", typeof(string)), ("Instance", typeof(string)), ("Counter", typeof(string)), ("Value", typeof(double)));
            _counters.Widths(170, 200, -220, 100);
            _cFilter = new TextBox { Width = 260 }; _cFilter.TextChanged += (s, a) => RefreshCurrent();
            var bar = new FlowLayoutPanel { Dock = DockStyle.Top, Height = Ui.S(32) };
            bar.Controls.Add(new Label { Text = "Filter:", AutoSize = true, Margin = new Padding(2, 7, 2, 0) }); bar.Controls.Add(_cFilter);
            var p = new Panel { Dock = DockStyle.Fill }; p.Controls.Add(_counters); p.Controls.Add(bar);
            AddTab("Counters", p, () =>
            {
                var c = _e.State.Counters; if (c == null) return; string f = _cFilter.Text.Trim();
                _counters.SetRows(c.Values.Where(v => f.Length == 0 || (v.Category + " " + v.Instance + " " + v.Counter).IndexOf(f, StringComparison.OrdinalIgnoreCase) >= 0)
                    .Select(v => (v.Category + "|" + v.Instance + "|" + v.Counter, new object[] { v.Category, v.Instance, v.Counter, Math.Round(v.Value, 3) })));
            });
        }

        // ------------------------------------------------------------------ Health
        private Grid _sinks, _jobs, _cfg; private TextBox _log;
        private void BuildHealth()
        {
            _sinks = new Grid(("Sink", typeof(string)), ("Folder", typeof(string)), ("State", typeof(string)), ("Queued", typeof(int)), ("Written", typeof(long)), ("Dropped", typeof(long)), ("Errors", typeof(long)), ("Last error", typeof(string)));
            _sinks.Widths(60, 320, 80, 60, 80, 70, 60, -200);
            _jobs = new Grid(("Collector", typeof(string)), ("Every s", typeof(int)), ("Runs", typeof(long)), ("Failures", typeof(long)), ("Timeouts", typeof(long)), ("Avg ms", typeof(double)), ("Max ms", typeof(double)), ("State", typeof(string)), ("Last error", typeof(string)));
            _jobs.Widths(130, 60, 60, 65, 65, 70, 70, 70, -250);
            _cfg = new Grid(("Setting", typeof(string)), ("Value", typeof(string))); _cfg.Widths(200, -200);
            _log = Ui.ReadOnlyText();
            var left = Ui.Split(Ui.Titled("Data sinks (local fail-over chain + share mirror)", _sinks), Ui.Titled("Collectors", _jobs), Orientation.Horizontal, 170);
            var right = Ui.Split(Ui.Titled("Configuration (" + (_e.Config.LoadedFrom ?? "defaults - no AVDSaPM.ini found") + ")", _cfg), Ui.Titled("Monitor log", _log), Orientation.Horizontal, 300);
            AddTab("Monitor health", Ui.Split(left, right, Orientation.Vertical, -64), () =>
            {
                _sinks.SetRows(_e.Store.Sinks.Select(s => (s.Name + s.Root, new object[] { s.Name, s.Root, s.State.ToString(), s.QueueCount, s.Written, s.Dropped, s.Errors, s.LastError })));
                _jobs.SetRows(_e.Scheduler.Stats.Select(j => (j.Name, new object[] { j.Name, j.IntervalSec, j.Runs, j.Failures, j.Timeouts, Math.Round(j.AvgMs, 1), Math.Round(j.MaxMs, 1), j.Hung ? "HUNG" : j.Running ? "running" : "idle", j.LastError })));
                _cfg.SetRows(_e.Config.All().Select(kv => (kv.Key, new object[] { kv.Key, kv.Value })));
                SetText(_log, string.Join(Environment.NewLine, Log.Snapshot().Reverse().Take(400).Select(l => l.ToString())));
            });
        }

        // ------------------------------------------------------------------ actions
        public void MarkIssue()
        {
            using (var d = new MarkIssueDialog())
            {
                if (d.ShowDialog(this) != DialogResult.OK) return;
                _e.Mark(d.Kind, d.Note);
                Snapshot("marker-" + d.Kind.Split(' ')[0].ToLowerInvariant());
            }
        }

        public void Snapshot(string reason)
        {
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    var f = SnapshotBuilder.Capture(_e, _e.InUserSession ? (int?)_e.SessionId : null, reason);
                    if (_e.InUserSession && _e.State.Atoms != null) AtomCollector.DumpToStore(_e, reason: reason);
                    BeginInvoke((Action)(() => MessageBox.Show(this, "Snapshot written to every data location:\n" + Redactor.Apply(Path.Combine(_e.Store.PrimaryRoot ?? "(memory)", Environment.MachineName, DateTime.Now.ToString("yyyy-MM-dd"), f)), "AVDSaPM")));
                }
                catch (Exception ex) { Log.Error("ui", "snapshot", ex); }
            });
        }

        private void AtomDump()
        {
            if (!_e.InUserSession) { MessageBox.Show(this, "Atom tables are per session; this process runs in session 0.", "AVDSaPM"); return; }
            ThreadPool.QueueUserWorkItem(_ => { try { var f = AtomCollector.DumpToStore(_e); BeginInvoke((Action)(() => MessageBox.Show(this, "Atom dump written: " + f, "AVDSaPM"))); } catch (Exception ex) { Log.Error("ui", "atom dump", ex); } });
        }

        private void OpenData()
        {
            var root = _e.Store.PrimaryRoot; if (root == null) return;
            var dir = Path.Combine(root, Environment.MachineName, DateTime.Now.ToString("yyyy-MM-dd"));
            try { Process.Start("explorer.exe", "\"" + (Directory.Exists(dir) ? dir : root) + "\""); } catch { }
        }

        private void OpenIni()
        {
            var path = _e.Config.LoadedFrom ?? Path.Combine(Config.ExeDir, Config.FileName);
            try
            {
                if (!File.Exists(path)) File.WriteAllLines(path, Config.NewFileHeader());
                Process.Start("notepad.exe", "\"" + path + "\"");
            }
            catch (Exception ex) { MessageBox.Show(this, "Cannot open " + path + ": " + ex.Message, "AVDSaPM"); }
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (!AllowClose && e.CloseReason == CloseReason.UserClosing) { e.Cancel = true; Hide(); ClosedToTray?.Invoke(); return; }
            _timer.Stop();
            base.OnFormClosing(e);
        }

        public event Action ClosedToTray;
    }

    public sealed class MarkIssueDialog : Form
    {
        private readonly ComboBox _kind = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 360 };
        private readonly TextBox _note = new TextBox { Multiline = true, Width = 360, Height = 90 };
        public string Kind => _kind.SelectedItem as string ?? "Other";
        public string Note => _note.Text;

        public MarkIssueDialog()
        {
            Text = "Mark an issue"; FormBorderStyle = FormBorderStyle.FixedDialog; MaximizeBox = MinimizeBox = false; StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(390, 230); Font = Theme.Body; Icon = IconFactory.App;
            _kind.Items.AddRange(new object[] { "Black screen at logon", "Slow / unresponsive", "Application not responding", "Disconnect / reconnect", "Apps fail to start / UI glitches", "Other" });
            _kind.SelectedIndex = 0;
            var ok = new Button { Text = "Mark && capture", DialogResult = DialogResult.OK, Width = 120, Location = new Point(250, 190) };
            var cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel, Width = 80, Location = new Point(160, 190) };
            Controls.Add(new Label { Text = "What is happening right now?", Location = new Point(14, 12), AutoSize = true });
            _kind.Location = new Point(14, 32); Controls.Add(_kind);
            Controls.Add(new Label { Text = "Notes (optional):", Location = new Point(14, 64), AutoSize = true });
            _note.Location = new Point(14, 84); Controls.Add(_note);
            Controls.Add(ok); Controls.Add(cancel); AcceptButton = ok; CancelButton = cancel;
        }
    }
}
