using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using AVDSaPM.Core;

namespace AVDSaPM.Collectors
{
    public sealed class AtomPattern { public string Pattern, Example; public int Count; }

    public sealed class AtomSnapshot
    {
        public DateTime Time;
        public int Global, User;
        public double GlobalPct => Global * 100.0 / AtomCollector.Capacity;
        public double UserPct => User * 100.0 / AtomCollector.Capacity;
        public List<AtomPattern> GlobalTop = new List<AtomPattern>(), UserTop = new List<AtomPattern>();
        public double ScanMs;
        public int SessionId;
    }

    /// <summary>
    /// Counts string atoms (0xC000-0xFFFF, 16 384 slots) in the global atom table (GlobalAddAtom,
    /// DDE, some frameworks) and the session's user atom table (RegisterWindowMessage,
    /// RegisterClipboardFormat, RegisterClass). Both are read-only lookups: no atoms are created.
    /// Only meaningful inside a user session, so it runs in the agent / console role.
    /// </summary>
    public sealed class AtomCollector : Collector
    {
        public const int Capacity = 0x4000;
        public override string Name => "atoms";
        public override int IntervalSeconds(Config c) => c.GetInt("AtomSeconds", 5, 3600);
        public override int TimeoutSeconds => 60;
        public override bool AppliesTo(Engine e) => e.InUserSession;

        private static readonly Regex Hex = new Regex(@"[0-9A-Fa-f]{6,}", RegexOptions.Compiled);
        private static readonly Regex Guid = new Regex(@"\{?[0-9A-Fa-f]{8}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{12}\}?", RegexOptions.Compiled);
        private static readonly Regex Digits = new Regex(@"\d+", RegexOptions.Compiled);
        private DateTime _lastDump = DateTime.MinValue, _lastDetailWrite = DateTime.MinValue;

        public static string Normalize(string name)
        {
            var s = Guid.Replace(name, "{guid}");
            s = Hex.Replace(s, "#");
            s = Digits.Replace(s, "#");
            return s.Length > 80 ? s.Substring(0, 80) + "…" : s;
        }

        public static (int count, List<string> names) Scan(bool user, bool keepNames)
        {
            var sb = new StringBuilder(512);
            var names = keepNames ? new List<string>(4096) : null;
            int count = 0;
            for (int a = 0xC000; a <= 0xFFFF; a++)
            {
                sb.Length = 0;
                int len = user ? Native.GetClipboardFormatName((uint)a, sb, sb.Capacity) : (int)Native.GlobalGetAtomName((ushort)a, sb, sb.Capacity);
                if (len > 0) { count++; names?.Add(sb.ToString()); }
            }
            return (count, names);
        }

        private static List<AtomPattern> Top(List<string> names, int n) =>
            names.GroupBy(Normalize).Select(g => new AtomPattern { Pattern = g.Key, Count = g.Count(), Example = g.First() })
                 .OrderByDescending(p => p.Count).Take(n).ToList();

        public override void Collect(Engine e)
        {
            var sw = Stopwatch.StartNew();
            var g = Scan(false, true);
            var u = Scan(true, true);
            sw.Stop();
            var snap = new AtomSnapshot { Time = DateTime.Now, Global = g.count, User = u.count, ScanMs = sw.Elapsed.TotalMilliseconds, SessionId = e.SessionId };
            snap.GlobalTop = Top(g.names, 25);
            snap.UserTop = Top(u.names, 25);
            e.State.Atoms = snap;
            var t = DateTime.UtcNow;
            e.History.Add("atomsGlobal", t, snap.Global);
            e.History.Add("atomsUser", t, snap.User);

            int warn = e.Config.GetInt("AtomWarnPct", 1, 100), crit = e.Config.GetInt("AtomCritPct", 1, 100);
            e.Alerts.Threshold("atoms-global", snap.GlobalPct, warn, crit, "Atoms",
                () => $"Global atom table {snap.Global}/{Capacity} ({snap.GlobalPct:0}%) - top: {Describe(snap.GlobalTop)}");
            e.Alerts.Threshold("atoms-user", snap.UserPct, warn, crit, "Atoms",
                () => $"User atom table (RegisterWindowMessage/Class/ClipboardFormat) {snap.User}/{Capacity} ({snap.UserPct:0}%) - top: {Describe(snap.UserTop)}");

            var rec = new Rec { { "session", e.SessionId }, { "global", snap.Global }, { "user", snap.User }, { "globalPct", snap.GlobalPct }, { "userPct", snap.UserPct }, { "scanMs", snap.ScanMs } };
            bool high = snap.GlobalPct >= warn || snap.UserPct >= warn;
            if (high || (t - _lastDetailWrite).TotalMinutes >= 10)
            {
                _lastDetailWrite = t;
                rec.Add("globalTop", snap.GlobalTop.Take(15).Select(p => new Rec { { "pattern", p.Pattern }, { "count", p.Count }, { "example", p.Example } }).ToList());
                rec.Add("userTop", snap.UserTop.Take(15).Select(p => new Rec { { "pattern", p.Pattern }, { "count", p.Count }, { "example", p.Example } }).ToList());
            }
            e.Store.Write("atoms", rec);

            // Capture the culprit while the session is still usable.
            if ((snap.GlobalPct >= crit || snap.UserPct >= crit) && (t - _lastDump).TotalMinutes >= 15)
            {
                _lastDump = t;
                DumpToStore(e, g.names, u.names, "threshold");
            }
        }

        public static string DumpToStore(Engine e, List<string> global = null, List<string> user = null, string reason = "manual")
        {
            global = global ?? Scan(false, true).names;
            user = user ?? Scan(true, true).names;
            var sb = new StringBuilder();
            sb.AppendLine($"AVDSaPM atom table dump - {DateTime.Now:yyyy-MM-dd HH:mm:ss} - session {e.SessionId} - reason: {reason}");
            sb.AppendLine($"Global atoms: {global.Count}/{Capacity}   User atoms: {user.Count}/{Capacity}");
            foreach (var (title, list) in new[] { ("GLOBAL ATOM TABLE", global), ("USER ATOM TABLE (RegisterWindowMessage / RegisterClass / RegisterClipboardFormat)", user) })
            {
                sb.AppendLine().AppendLine("==== " + title + " - by pattern ====");
                foreach (var p in Top(list, 1000)) sb.AppendLine($"{p.Count,6}  {p.Pattern}    e.g. {p.Example}");
                sb.AppendLine().AppendLine("==== " + title + " - all names ====");
                foreach (var n in list.OrderBy(x => x, StringComparer.OrdinalIgnoreCase)) sb.AppendLine(n);
            }
            string file = $"atoms-dump-{e.RoleTag}-{DateTime.Now:HHmmss}.txt";
            e.Store.WriteFile(file, sb.ToString());
            Log.Warn("atoms", $"atom dump written ({reason}): {file}");
            return file;
        }

        private static string Describe(List<AtomPattern> top) => string.Join(", ", top.Take(3).Select(p => p.Pattern + " ×" + p.Count));
    }
}
