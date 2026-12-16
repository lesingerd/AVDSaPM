using System;
using System.Collections.Generic;
using System.Diagnostics.Eventing.Reader;
using System.Globalization;
using System.IO;
using System.Linq;
using AVDSaPM.Core;

namespace AVDSaPM.Collectors
{
    public sealed class LogonEntry { public DateTime Time; public int Id, SessionId = -1; public string User = "", Address = "", Kind = ""; }
    public sealed class TimelineItem { public DateTime Time; public double Offset, Gap; public string Source = "", Label = "", Message = "", Level = ""; public int Id; }
    public sealed class TraceSummaryRow { public DateTime Time; public int Session; public string User = "", Trigger = "", Milestones = "", Flags = "", Evidence = ""; public bool BlackScreen; }

    /// <summary>Reconstructs logons from event logs (works without the service) and reads service trace summaries from disk.</summary>
    public static class LogonTimeline
    {
        private const string Lsm = "Microsoft-Windows-TerminalServices-LocalSessionManager/Operational";

        public static List<LogonEntry> RecentLogons(int days = 3, int max = 200)
        {
            var list = new List<LogonEntry>();
            try
            {
                var q = new EventLogQuery(Lsm, PathType.LogName, $"*[System[(EventID=21 or EventID=25) and TimeCreated[timediff(@SystemTime) <= {days * 86400000L}]]]") { ReverseDirection = true };
                using (var r = new EventLogReader(q))
                    for (int i = 0; i < max; i++)
                        using (var rec = r.ReadEvent())
                        {
                            if (rec == null) break;
                            var le = new LogonEntry { Time = rec.TimeCreated ?? DateTime.MinValue, Id = rec.Id, Kind = rec.Id == 21 ? "logon" : "reconnect" };
                            try
                            {
                                var p = rec.Properties;
                                if (p.Count > 0) le.User = Convert.ToString(p[0].Value, CultureInfo.InvariantCulture);
                                if (p.Count > 1) int.TryParse(Convert.ToString(p[1].Value, CultureInfo.InvariantCulture), out le.SessionId);
                                if (p.Count > 2) le.Address = Convert.ToString(p[2].Value, CultureInfo.InvariantCulture);
                            }
                            catch { }
                            list.Add(le);
                        }
            }
            catch (Exception ex) { Log.Debug("timeline", "logons: " + ex.Message); }
            return list;
        }

        private static readonly (string ch, string filter)[] Sources =
        {
            (Lsm, null),
            ("Microsoft-Windows-TerminalServices-RemoteConnectionManager/Operational", null),
            ("Microsoft-Windows-User Profile Service/Operational", null),
            ("Microsoft-Windows-Winlogon/Operational", null),
            ("Microsoft-Windows-GroupPolicy/Operational", "Level=1 or Level=2 or Level=3 or EventID=4000 or EventID=4001 or EventID=8000 or EventID=8001 or EventID=5016 or EventID=7016 or EventID=6016"),
            ("Microsoft-Windows-Shell-Core/Operational", "Level=1 or Level=2 or Level=3 or EventID=9705 or EventID=9706 or EventID=9707 or EventID=9708"),
            ("Microsoft-FSLogix-Apps/Operational", null),
            ("Microsoft-FSLogix-Apps/Admin", null),
            ("Microsoft-FSLogix-CloudCache/Admin", null),
            ("Microsoft-Windows-AppReadiness/Admin", null),
            ("Microsoft-Windows-RemoteDesktopServices-RdpCoreCDV/Operational", "Level=1 or Level=2 or Level=3"),
            ("Microsoft-Windows-RemoteDesktopServices-RdpCoreTS/Operational", "Level=1 or Level=2 or Level=3"),
            ("Application", "Level=1 or Level=2 or EventID=1002"),
            ("System", "Level=1 or Level=2 or Level=3"),
        };

        private static readonly Dictionary<string, string> Labels = new Dictionary<string, string>
        {
            ["LocalSessionManager/21"] = "Session logon succeeded", ["LocalSessionManager/22"] = "Shell start notification", ["LocalSessionManager/23"] = "Session logoff",
            ["LocalSessionManager/24"] = "Session disconnected", ["LocalSessionManager/25"] = "Session reconnected", ["LocalSessionManager/41"] = "Begin session arbitration",
            ["LocalSessionManager/42"] = "End session arbitration", ["RemoteConnectionManager/1149"] = "User authentication succeeded", ["RemoteConnectionManager/261"] = "Listener received connection",
            ["User Profile Service/1"] = "Profile: logon notification received", ["User Profile Service/2"] = "Profile: logon notification finished",
            ["User Profile Service/67"] = "Profile: logon type", ["User Profile Service/5"] = "Profile: registry hive loaded",
            ["Winlogon/811"] = "Winlogon subscriber start", ["Winlogon/812"] = "Winlogon subscriber end", ["Winlogon/1"] = "Winlogon notification start", ["Winlogon/2"] = "Winlogon notification end",
            ["GroupPolicy/4001"] = "GP: user policy start", ["GroupPolicy/8001"] = "GP: user policy end", ["GroupPolicy/4000"] = "GP: computer policy start", ["GroupPolicy/8000"] = "GP: computer policy end",
            ["GroupPolicy/5016"] = "GP: extension completed", ["GroupPolicy/7016"] = "GP: extension failed",
            ["Shell-Core/9705"] = "Run keys: start", ["Shell-Core/9706"] = "Run keys: finished", ["Shell-Core/9707"] = "Run command start", ["Shell-Core/9708"] = "Run command end",
        };

        public static List<TimelineItem> Build(DateTime anchor, int beforeSec = 120, int afterSec = 600)
        {
            var from = anchor.AddSeconds(-beforeSec).ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);
            var to = anchor.AddSeconds(afterSec).ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);
            var items = new List<TimelineItem>();
            foreach (var (ch, filter) in Sources)
            {
                try
                {
                    var evs = EventCollector.Query(ch, filter, $"TimeCreated[@SystemTime>='{from}' and @SystemTime<='{to}']", false, 400);
                    string shortCh = ch.Replace("Microsoft-Windows-", "").Replace("TerminalServices-", "").Replace("/Operational", "").Replace("/Admin", " (Admin)");
                    foreach (var ev in evs)
                    {
                        var key = shortCh.Replace(" (Admin)", "") + "/" + ev.Id;
                        items.Add(new TimelineItem { Time = ev.Time, Id = ev.Id, Source = shortCh, Level = ev.Level, Message = ev.Message,
                            Label = Labels.TryGetValue(key, out var l) ? l : (ch.Contains("FSLogix") ? "FSLogix " + ev.Id : ev.Provider + " " + ev.Id) });
                    }
                }
                catch { }
            }
            items = items.OrderBy(i => i.Time).ToList();
            for (int i = 0; i < items.Count; i++)
            {
                items[i].Offset = (items[i].Time - anchor).TotalSeconds;
                items[i].Gap = i == 0 ? 0 : (items[i].Time - items[i - 1].Time).TotalSeconds;
            }
            return items;
        }

        public static List<TraceSummaryRow> LoadTraceSummaries(DataStore store, int days = 2)
        {
            var rows = new List<TraceSummaryRow>();
            foreach (var root in new[] { store?.PrimaryRoot, Path.Combine(Config.ProgramDataDir, "data") }.Where(r => r != null).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                for (int d = 0; d < days; d++)
                {
                    var dir = Path.Combine(root, Environment.MachineName, DateTime.Now.AddDays(-d).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
                    if (!Directory.Exists(dir)) continue;
                    foreach (var f in Directory.GetFiles(dir, "*-logon-*.jsonl"))
                    {
                        try
                        {
                            using (var fs = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                            using (var sr = new StreamReader(fs))
                            {
                                string line;
                                while ((line = sr.ReadLine()) != null)
                                {
                                    if (line.IndexOf("\"kind\":\"summary\"", StringComparison.Ordinal) < 0) continue;
                                    var o = Json.Parse(line);
                                    if (o == null) continue;
                                    var r = new TraceSummaryRow
                                    {
                                        Session = Convert.ToInt32(Json.Path(o, "session") ?? -1), User = Json.PathStr(o, "user"), Trigger = Json.PathStr(o, "trigger"),
                                        BlackScreen = Json.Path(o, "blackScreen") is bool b && b, Evidence = Json.PathStr(o, "evidence"),
                                    };
                                    DateTime.TryParse(Json.PathStr(o, "start"), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out r.Time);
                                    if (Json.Path(o, "milestones") is IDictionary<string, object> ms)
                                        r.Milestones = string.Join(", ", ms.Select(kv => kv.Key.Replace(".exe", "") + " " + Convert.ToString(kv.Value, CultureInfo.InvariantCulture) + "s"));
                                    if (Json.Path(o, "flags") is object[] fl) r.Flags = string.Join("; ", fl.Select(x => Convert.ToString(x)));
                                    rows.Add(r);
                                }
                            }
                        }
                        catch { }
                    }
                }
                if (rows.Count > 0) break;
            }
            return rows.OrderByDescending(r => r.Time).ToList();
        }
    }
}
