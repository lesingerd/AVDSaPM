using System;
using System.Collections.Generic;
using System.Data;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Linq;
using System.Windows.Forms;
using AVDSaPM.Core;

namespace AVDSaPM.UI
{
    public static class Theme
    {
        public static readonly Color Back = Color.FromArgb(246, 247, 249);
        public static readonly Color Card = Color.White;
        public static readonly Color Border = Color.FromArgb(222, 225, 230);
        public static readonly Color Text = Color.FromArgb(32, 33, 36);
        public static readonly Color Muted = Color.FromArgb(95, 99, 104);
        public static readonly Color Accent = Color.FromArgb(0, 120, 212);
        public static readonly Color Ok = Color.FromArgb(16, 124, 16);
        public static readonly Color Warn = Color.FromArgb(202, 128, 0);
        public static readonly Color Crit = Color.FromArgb(196, 43, 28);
        public static readonly Color Graph = Color.FromArgb(0, 120, 212);
        public static readonly Font Title = new Font("Segoe UI", 8.5f, FontStyle.Regular);
        public static readonly Font Value = new Font("Segoe UI Semibold", 16f, FontStyle.Regular);
        public static readonly Font Small = new Font("Segoe UI", 8f, FontStyle.Regular);
        public static readonly Font Body = new Font("Segoe UI", 9f, FontStyle.Regular);
        public static readonly Font Mono = new Font("Consolas", 9f, FontStyle.Regular);
        public static Color For(AlertSeverity s) => s == AlertSeverity.Critical ? Crit : s == AlertSeverity.Warning ? Warn : Ok;
        public static Color ForStatus(string s) => s == "FAIL" ? Crit : s == "WARN" ? Warn : s == "OK" ? Ok : Muted;
    }

    /// <summary>Read-only, fast DataGridView bound to a keyed DataTable that is updated in place (keeps sort, scroll, selection).</summary>
    public sealed class Grid : DataGridView
    {
        private readonly DataTable _t = new DataTable();
        private readonly Dictionary<string, DataRow> _rows = new Dictionary<string, DataRow>();
        public Func<DataGridViewRow, Color?> RowColor;

        public Grid(params (string name, Type type)[] cols)
        {
            DoubleBuffered = true;
            ReadOnly = true; AllowUserToAddRows = false; AllowUserToDeleteRows = false; AllowUserToResizeRows = false;
            RowHeadersVisible = false; SelectionMode = DataGridViewSelectionMode.FullRowSelect; MultiSelect = true;
            BackgroundColor = Theme.Card; BorderStyle = BorderStyle.None; GridColor = Theme.Border;
            AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.None;
            ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.DisableResizing; ColumnHeadersHeight = Ui.S(26);
            EnableHeadersVisualStyles = false;
            ColumnHeadersDefaultCellStyle.BackColor = Theme.Back; ColumnHeadersDefaultCellStyle.Font = Theme.Small;
            DefaultCellStyle.Font = Theme.Body; DefaultCellStyle.SelectionBackColor = Color.FromArgb(204, 228, 247); DefaultCellStyle.SelectionForeColor = Theme.Text;
            RowTemplate.Height = Ui.S(22);
            Dock = DockStyle.Fill;
            _t.Columns.Add("_key", typeof(string));
            foreach (var (n, ty) in cols) _t.Columns.Add(n, ty);
            DataSource = new DataView(_t);
            DataBindingComplete += (s, e) =>
            {
                if (Columns.Contains("_key")) Columns["_key"].Visible = false;
                foreach (var h in _hidden) if (Columns.Contains(h)) Columns[h].Visible = false;
                ApplyWidths();
            };
            CellFormatting += OnFormat;
        }

        private readonly HashSet<string> _hidden = new HashSet<string>();
        /// <summary>Columns kept for sorting only.</summary>
        public void Hide(params string[] cols) { foreach (var c in cols) { _hidden.Add(c); if (Columns.Contains(c)) Columns[c].Visible = false; } }

        private int[] _widths;
        public void Widths(params int[] w) { _widths = w; ApplyWidths(); }

        private void ApplyWidths()
        {
            var w = _widths;
            if (w == null || Columns.Count < 2) return;
            for (int i = 0; i < w.Length && i + 1 < Columns.Count; i++)
            {
                var c = Columns[i + 1];
                if (w[i] < 0) { c.AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill; c.MinimumWidth = Ui.S(-w[i]); c.FillWeight = -w[i]; }
                else { c.AutoSizeMode = DataGridViewAutoSizeColumnMode.None; c.Width = Ui.S(w[i]); }
                if (_t.Columns[i + 1].DataType == typeof(double) || _t.Columns[i + 1].DataType == typeof(int) || _t.Columns[i + 1].DataType == typeof(long))
                { c.DefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleRight; if (_t.Columns[i + 1].DataType == typeof(double)) c.DefaultCellStyle.Format = "N1"; }
            }
        }

        public void Sort(string col, bool desc)
        {
            if (DataSource is DataView dv && string.IsNullOrEmpty(dv.Sort)) dv.Sort = col + (desc ? " DESC" : " ASC");
        }

        private void OnFormat(object sender, DataGridViewCellFormattingEventArgs e)
        {
            if (e.Value is string s && Redactor.Enabled) { e.Value = Redactor.Apply(s); e.FormattingApplied = true; }
            if (e.Value is double d && double.IsNaN(d)) { e.Value = ""; e.FormattingApplied = true; }
            if (RowColor != null && e.RowIndex >= 0)
            {
                Color? c = null;
                try { c = RowColor(Rows[e.RowIndex]); } catch { }
                if (c.HasValue) e.CellStyle.ForeColor = c.Value;
            }
        }

        /// <summary>Replace the content with these keyed rows, updating in place.</summary>
        public void SetRows(IEnumerable<(string key, object[] values)> rows)
        {
            var seen = new HashSet<string>();
            _t.BeginLoadData();
            try
            {
                foreach (var (key, values) in rows)
                {
                    if (!seen.Add(key)) continue;
                    var vals = new object[values.Length + 1];
                    vals[0] = key;
                    for (int i = 0; i < values.Length; i++) vals[i + 1] = values[i] ?? DBNull.Value;
                    if (_rows.TryGetValue(key, out var row))
                    {
                        bool diff = false;
                        for (int i = 1; i < vals.Length && !diff; i++) if (!Equals(row[i], vals[i])) diff = true;
                        if (diff) row.ItemArray = vals;
                    }
                    else _rows[key] = _t.Rows.Add(vals);
                }
                foreach (var k in _rows.Keys.Where(k => !seen.Contains(k)).ToList()) { _rows[k].Delete(); _rows.Remove(k); }
                _t.AcceptChanges();
            }
            catch (Exception ex) { Log.Debug("ui", "grid: " + ex.Message); }
            finally { _t.EndLoadData(); }
        }

        /// <summary>Key of the selected row. SelectedRows first: SelectionChanged fires before CurrentRow moves.</summary>
        public string SelectedKey => (SelectedRows.Count > 0 ? SelectedRows[0] : CurrentRow)?.Cells["_key"]?.Value as string;
    }

    /// <summary>Headline value with a sparkline (Task Manager style). Owner-drawn, cached GDI objects only.</summary>
    public sealed class MetricCard : Control
    {
        public string Title = "", ValueText = "-", Sub = "";
        public Series Series; public double FixedMax = double.NaN;
        public AlertSeverity Level = AlertSeverity.Info; public bool Unknown = true;
        private static readonly Pen BorderPen = new Pen(Theme.Border);
        private static readonly Pen GraphPen = new Pen(Theme.Graph, 1.5f) { LineJoin = LineJoin.Round };
        private static readonly Brush GraphFill = new SolidBrush(Color.FromArgb(40, Theme.Graph));
        private static readonly Brush TextBrush = new SolidBrush(Theme.Text), MutedBrush = new SolidBrush(Theme.Muted);
        private static readonly Pen GridPen = new Pen(Color.FromArgb(235, 237, 240));
        private static readonly StringFormat NoWrap = new StringFormat(StringFormatFlags.NoWrap) { Trimming = StringTrimming.EllipsisCharacter };

        public MetricCard() { DoubleBuffered = true; Size = new Size(Ui.S(232), Ui.S(112)); Margin = new Padding(Ui.S(6)); BackColor = Theme.Card; }

        protected override void OnPaint(PaintEventArgs pe)
        {
            var g = pe.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            var r = new Rectangle(0, 0, Width - 1, Height - 1);
            g.DrawRectangle(BorderPen, r);
            using (var stripe = new SolidBrush(Unknown ? Theme.Border : Theme.For(Level))) g.FillRectangle(stripe, 0, 0, Ui.S(4), Height);
            int x0 = Ui.S(10), y = Ui.S(4);
            g.DrawString(Redactor.Apply(Title), Theme.Title, MutedBrush, new RectangleF(x0, y, Width - x0 - 4, Theme.Title.Height + 2), NoWrap);
            y += Theme.Title.Height;
            g.DrawString(Redactor.Apply(ValueText), Theme.Value, TextBrush, new RectangleF(x0 - 2, y, Width - x0, Theme.Value.Height + 2), NoWrap);
            y += Theme.Value.Height;
            g.DrawString(Redactor.Apply(Sub), Theme.Small, MutedBrush, new RectangleF(x0, y, Width - x0 - 4, Theme.Small.Height + 2), NoWrap);
            y += Theme.Small.Height + Ui.S(3);
            var plot = new Rectangle(x0, y, Width - x0 - Ui.S(8), Math.Max(Ui.S(10), Height - y - Ui.S(6)));
            for (int i = 1; i < 3; i++) g.DrawLine(GridPen, plot.Left, plot.Top + plot.Height * i / 3, plot.Right, plot.Top + plot.Height * i / 3);
            if (Series == null) return;
            var (t, v) = Series.Snapshot(TimeSpan.FromMinutes(60));
            if (v.Length < 2) return;
            double spanMin = Math.Min(60, Math.Max(2, (DateTime.UtcNow - t[0]).TotalMinutes)); // fill the width while history builds up
            double max = double.IsNaN(FixedMax) ? Math.Max(1e-9, v.Max() * 1.1) : FixedMax;
            double min = double.IsNaN(FixedMax) ? Math.Min(0, v.Min()) : 0;
            var t0 = DateTime.UtcNow.AddMinutes(-spanMin);
            var pts = new PointF[v.Length];
            for (int i = 0; i < v.Length; i++)
            {
                float x = plot.Left + (float)((t[i] - t0).TotalSeconds / (spanMin * 60) * plot.Width);
                float py = plot.Bottom - (float)((v[i] - min) / (max - min) * plot.Height);
                pts[i] = new PointF(Math.Max(plot.Left, x), Math.Max(plot.Top, Math.Min(plot.Bottom, py)));
            }
            using (var path = new GraphicsPath())
            {
                path.AddLines(pts);
                path.AddLine(pts[pts.Length - 1], new PointF(pts[pts.Length - 1].X, plot.Bottom));
                path.AddLine(new PointF(pts[pts.Length - 1].X, plot.Bottom), new PointF(pts[0].X, plot.Bottom));
                path.CloseFigure();
                g.FillPath(GraphFill, path);
            }
            g.DrawLines(GraphPen, pts);
        }
    }

    public static class Ui
    {
        /// <summary>DPI scale factor (1.0 at 96 DPI). The app is DPI aware, so fixed pixel sizes must be scaled.</summary>
        public static readonly float K = GetK();
        private static float GetK() { try { using (var g = Graphics.FromHwnd(IntPtr.Zero)) return Math.Max(1f, g.DpiX / 96f); } catch { return 1f; } }
        public static int S(int px) => (int)Math.Round(px * K);

        // ---- error containment: a UI error is logged and counted, never shown as a dialog.
        private static readonly object FaultGate = new object();
        private static int _faults; private static DateTime _faultWindow = DateTime.UtcNow;
        /// <summary>UI errors within a minute that trigger a rebuild of the UI (fresh windows / handles).</summary>
        public const int FaultsBeforeRestart = 10;

        /// <summary>Runs a UI action; an exception is logged and counted instead of escaping to WinForms.</summary>
        public static void Guard(string where, Action a)
        {
            try { a(); }
            catch (Exception ex) { Fault(where, ex); }
        }

        /// <summary>Event handler wrapped in <see cref="Guard"/>.</summary>
        public static EventHandler G(string where, EventHandler h) => (s, e) => Guard(where, () => h(s, e));

        /// <summary>
        /// Records a UI error. When the session is unstable (atom table / desktop heap / GDI exhausted)
        /// errors repeat quickly: after <see cref="FaultsBeforeRestart"/> in a minute the UI is rebuilt
        /// (Program retries with back-off and relaunches the process if that keeps failing).
        /// </summary>
        public static void Fault(string where, Exception ex)
        {
            int n;
            lock (FaultGate)
            {
                if ((DateTime.UtcNow - _faultWindow).TotalMinutes >= 1) { _faultWindow = DateTime.UtcNow; _faults = 0; }
                n = ++_faults;
            }
            if (n <= 3) Log.Warn("ui", $"UI error in {where} (UI keeps running): {Log.Describe(ex)}");
            else if (n == 4) Log.Warn("ui", "more UI errors this minute - not logging each one");
            if (n == FaultsBeforeRestart) Program.RequestUiRestart($"{n} UI errors within a minute (last in {where}: {ex.GetType().Name}: {ex.Message})");
        }

        public static TextBox ReadOnlyText(bool mono = true) => new TextBox
        {
            Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Both, WordWrap = false, Dock = DockStyle.Fill,
            Font = mono ? Theme.Mono : Theme.Body, BackColor = Theme.Card, BorderStyle = BorderStyle.None,
        };

        public static Label Header(string text) => new Label { Text = text, Dock = DockStyle.Top, Height = S(24), AutoEllipsis = true, Font = new Font("Segoe UI Semibold", 9.5f), ForeColor = Theme.Text, Padding = new Padding(2, 4, 0, 0) };

        public static SplitContainer Split(Control a, Control b, Orientation o, int dist)
        {
            var s = new SplitContainer { Dock = DockStyle.Fill, Orientation = o, BackColor = Theme.Border };
            s.Panel1.BackColor = Theme.Back; s.Panel2.BackColor = Theme.Back;
            s.Panel1.Controls.Add(a); s.Panel2.Controls.Add(b);
            if (dist >= 0) { s.HandleCreated += (x, y) => { try { s.SplitterDistance = S(dist); } catch { } }; return s; }
            // negative = percent of the available size, applied once the container has been laid out;
            // after that SplitContainer (FixedPanel.None) keeps the proportion on resize
            bool applied = false;
            s.SizeChanged += (x, y) =>
            {
                int span = o == Orientation.Vertical ? s.Width : s.Height;
                if (applied || span < 100) return;
                applied = true;
                try { s.SplitterDistance = span * -dist / 100; } catch { }
            };
            return s;
        }

        public static Panel Titled(string title, Control c)
        {
            var p = new Panel { Dock = DockStyle.Fill, Padding = new Padding(6), BackColor = Theme.Back };
            p.Controls.Add(c);
            p.Controls.Add(Header(title));
            return p;
        }

        public static string F(double v, string fmt = "0.0") => double.IsNaN(v) ? "-" : v.ToString(fmt);
        public static object N(double v) => double.IsNaN(v) || double.IsInfinity(v) ? (object)null : Math.Round(v, 1);
    }
}
