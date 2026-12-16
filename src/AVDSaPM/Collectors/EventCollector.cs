using System;
using System.Collections.Generic;
using System.Diagnostics.Eventing.Reader;
using System.Globalization;
using System.IO;
using System.Linq;
using AVDSaPM.Core;

namespace AVDSaPM.Collectors
{
    public sealed class EventItem
    {
        public DateTime Time; public string Channel, Provider, Level, Message; public int Id; public long RecordId;
        public string Short => Channel.Replace("Microsoft-Windows-", "").Replace("/Operational", "");
    }

    public sealed class EventBuffer
    {
        private readonly LinkedList<EventItem> _l = new LinkedList<EventItem>();
        private readonly int _cap;
        public EventBuffer(int cap) { _cap = cap; }
        public void Add(EventItem e) { lock (_l) { _l.AddLast(e); while (_l.Count > _cap) _l.RemoveFirst(); } }
        public List<EventItem> Snapshot() { lock (_l) return _l.OrderByDescending(x => x.Time).ToList(); }
    }

    /// <summary>
    /// Incremental reader for the event logs that explain logon, profile, RDP, FSLogix, AVD agent,
    /// storage and resource-exhaustion problems. Bookmarks are persisted, so events raised while the
    /// tool was not running (crash, reboot) are still captured on the next start.
    /// </summary>
    public sealed class EventCollector : Collector
    {
        public override string Name => "events";
        public override int IntervalSeconds(Config c) => c.GetInt("EventSeconds", 5, 3600);
        public override int TimeoutSeconds => 120;
        public override int InitialDelaySeconds => 4;

        public const string Errors = "Level=1 or Level=2 or Level=3";
        public static readonly (string channel, string filter)[] Channels =
        {
            ("System", Errors + " or EventID=6005 or EventID=6006 or EventID=6008 or EventID=1074 or EventID=12 or EventID=13 or EventID=41 or EventID=2004"),
            ("Application", "Level=1 or Level=2 or EventID=1001 or EventID=1002"),
            ("Application", "Provider[@Name='WVD-Agent' or @Name='WVD-Agent-Updater' or @Name='WVD-BootLoader' or @Name='RDAgentBootLoader' or @Name='RDAgent' or @Name='RDInfraAgent' or @Name='Microsoft.RDInfra.RDAgent.Service' or @Name='AVDSaPM']"),
            ("Microsoft-Windows-TerminalServices-LocalSessionManager/Operational", null),
            ("Microsoft-Windows-TerminalServices-LocalSessionManager/Admin", null),
            ("Microsoft-Windows-TerminalServices-RemoteConnectionManager/Operational", null),
            ("Microsoft-Windows-TerminalServices-RemoteConnectionManager/Admin", null),
            ("Microsoft-Windows-RemoteDesktopServices-RdpCoreCDV/Operational", Errors),
            ("Microsoft-Windows-RemoteDesktopServices-RdpCoreTS/Operational", Errors),
            ("Microsoft-Windows-RemoteDesktopServices-SessionServices/Operational", Errors),
            ("Microsoft-Windows-User Profile Service/Operational", null),
            ("Microsoft-Windows-Winlogon/Operational", null),
            ("Microsoft-Windows-GroupPolicy/Operational", Errors + " or EventID=4000 or EventID=4001 or EventID=8000 or EventID=8001 or EventID=5016 or EventID=6016 or EventID=7016"),
            ("Microsoft-Windows-Shell-Core/Operational", Errors + " or EventID=9705 or EventID=9706 or EventID=9707 or EventID=9708 or EventID=62170 or EventID=62171"),
            ("Microsoft-Windows-AppReadiness/Admin", null),
            ("Microsoft-Windows-AppReadiness/Operational", Errors),
            ("Microsoft-FSLogix-Apps/Admin", null),
            ("Microsoft-FSLogix-Apps/Operational", null),
            ("Microsoft-FSLogix-CloudCache/Admin", null),
            ("Microsoft-FSLogix-CloudCache/Operational", Errors),
            ("Microsoft-Windows-Resource-Exhaustion-Detector/Operational", null),
            ("Microsoft-Windows-SMBClient/Connectivity", Errors),
            ("Microsoft-Windows-SMBClient/Operational", Errors),
            ("Microsoft-Windows-SMBClient/Security", Errors),
            ("Microsoft-Windows-Diagnostics-Performance/Operational", null),
            ("Microsoft-Windows-Kernel-PnP/Configuration", Errors),
            ("Microsoft-Windows-Ntfs/Operational", Errors),
            ("Microsoft-Windows-StorageSpaces-Driver/Operational", Errors),
            ("Microsoft-Windows-Hyper-V-Guest-Drivers/Admin", Errors),
            ("Microsoft-Windows-Win32k/Operational", Errors),
            ("Microsoft-Windows-Dwm-Core/Operational", Errors),
        };

        private readonly Dictionary<string, long> _bookmarks = new Dictionary<string, long>();
        private readonly Dictionary<string, DateTime> _missing = new Dictionary<string, DateTime>();
        private bool _loaded;
        private string BookmarkFile(Engine e) => Path.Combine(Config.StateDir, "events-" + e.RoleTag + ".txt");

        private static string Key(int i) => i + ":" + Channels[i].channel;

        public override void Collect(Engine e)
        {
            bool write = e.OwnsSystemData || e.Role != Role.Agent;
            if (!_loaded) { LoadBookmarks(e); }
            bool changed = false;
            int writtenTotal = 0;
            for (int i = 0; i < Channels.Length; i++)
            {
                var (ch, filter) = Channels[i];
                string key = Key(i);
                if (_missing.TryGetValue(key, out var when) && (DateTime.UtcNow - when).TotalMinutes < 30) continue;
                try
                {
                    if (!_loaded || !_bookmarks.ContainsKey(key))
                    {
                        // First look: recent context for the UI, and catch-up from a persisted bookmark.
                        var recent = Query(ch, filter, "TimeCreated[timediff(@SystemTime) <= 21600000]", true, 300);
                        recent.Reverse();
                        long persisted = _bookmarks.TryGetValue(key, out var b) ? b : -1;
                        foreach (var ev in recent)
                        {
                            e.State.Events.Add(ev);
                            if (write && (persisted < 0 || ev.RecordId > persisted) && writtenTotal++ < 3000) e.Store.Write("events", ToRec(ev));
                        }
                        if (persisted >= 0)
                        {
                            long top = recent.Count > 0 ? recent.Max(x => x.RecordId) : persisted;
                            // older-than-6h gap after a long outage: read forward from the bookmark
                            if (recent.Count == 0 || recent.Min(x => x.RecordId) > persisted + 1)
                                foreach (var ev in Query(ch, filter, "EventRecordID > " + persisted, false, 1000).Where(x => recent.All(r => r.RecordId != x.RecordId)))
                                    if (write && writtenTotal++ < 3000) e.Store.Write("events", ToRec(ev));
                            _bookmarks[key] = Math.Max(top, persisted);
                        }
                        else _bookmarks[key] = recent.Count > 0 ? recent.Max(x => x.RecordId) : LastRecordId(ch);
                        changed = true;
                        continue;
                    }
                    long last = LastRecordId(ch);           // read the end first so nothing is skipped
                    if (last <= _bookmarks[key]) continue;
                    var items = Query(ch, filter, "EventRecordID > " + _bookmarks[key] + " and EventRecordID <= " + last, false, 500);
                    foreach (var ev in items)
                    {
                        e.State.Events.Add(ev);
                        if (write && writtenTotal++ < 3000) e.Store.Write("events", ToRec(ev));
                        _bookmarks[key] = Math.Max(_bookmarks[key], ev.RecordId);
                        changed = true;
                        Interpret(e, ev);
                    }
                    if (items.Count < 500 && last > _bookmarks[key]) { _bookmarks[key] = last; changed = true; }
                }
                catch (EventLogNotFoundException) { _missing[key] = DateTime.UtcNow; }
                catch (EventLogException ex) when (ex.Message.IndexOf("not found", StringComparison.OrdinalIgnoreCase) >= 0) { _missing[key] = DateTime.UtcNow; }
                catch (UnauthorizedAccessException) { _missing[key] = DateTime.UtcNow; }
                catch (Exception ex) { Log.Debug("events", ch + ": " + ex.Message); }
            }
            _loaded = true;
            if (changed) SaveBookmarks(e);
        }

        /// <summary>Alerts for events that directly explain our two problem classes.</summary>
        private static void Interpret(Engine e, EventItem ev)
        {
            string ch = ev.Channel;
            if (ch.EndsWith("Resource-Exhaustion-Detector/Operational") && ev.Id == 2004)
                e.Alerts.Raise("red-2004", AlertSeverity.Critical, "Memory", "Windows diagnosed low virtual memory (2004): " + Short(ev.Message));
            else if (ch == "System" && ev.Provider == "EventLog" && ev.Id == 6008)
                e.Alerts.Raise("unexpected-shutdown", AlertSeverity.Warning, "System", "Previous shutdown was unexpected (6008) " + ev.Time);
            else if (ch.StartsWith("Microsoft-FSLogix") && (ev.Level == "Error" || ev.Level == "Critical"))
                e.Alerts.Raise("fsl-event:" + ev.Id, AlertSeverity.Warning, "FSLogix", $"FSLogix event {ev.Id}: " + Short(ev.Message));
            else if (ch.StartsWith("Microsoft-Windows-User Profile Service") && (ev.Level == "Error" || ev.Level == "Warning"))
                e.Alerts.Raise("profsvc:" + ev.Id, AlertSeverity.Warning, "Logon", $"User Profile Service {ev.Id}: " + Short(ev.Message));
            else if (ch == "System" && (ev.Provider == "disk" || ev.Provider == "storvsc" || ev.Provider == "Ntfs") && (ev.Id == 129 || ev.Id == 153 || ev.Id == 157 || ev.Id == 140 || ev.Id == 55))
                e.Alerts.Raise("storage-event:" + ev.Provider + ev.Id, AlertSeverity.Warning, "Storage", $"{ev.Provider} {ev.Id}: " + Short(ev.Message));
            else if (ch == "Application" && ev.Id == 1002)
                e.Alerts.Raise("app-hang", AlertSeverity.Info, "Process", "Application hang: " + Short(ev.Message));
        }

        private static string Short(string m) { m = (m ?? "").Replace("\r", " ").Replace("\n", " "); return m.Length > 220 ? m.Substring(0, 220) + "…" : m; }

        public static List<EventItem> Query(string channel, string filter, string extra, bool reverse, int max)
        {
            string cond = string.IsNullOrEmpty(filter) ? extra : "(" + filter + ") and " + extra;
            if (filter != null && filter.StartsWith("Provider[")) cond = filter + " and " + extra;
            var q = new EventLogQuery(channel, PathType.LogName, "*[System[" + cond + "]]") { ReverseDirection = reverse };
            var list = new List<EventItem>();
            using (var r = new EventLogReader(q))
            {
                for (int n = 0; n < max; n++)
                {
                    using (var rec = r.ReadEvent(TimeSpan.FromSeconds(10)))
                    {
                        if (rec == null) break;
                        list.Add(Convert(rec, channel));
                    }
                }
            }
            return list;
        }

        public static EventItem Convert(EventRecord rec, string channel)
        {
            string msg;
            try { msg = rec.FormatDescription(); } catch { msg = null; }
            if (string.IsNullOrEmpty(msg))
            {
                try { msg = "props: " + string.Join(" | ", rec.Properties.Select(p => System.Convert.ToString(p.Value, CultureInfo.InvariantCulture))); }
                catch { msg = ""; }
            }
            msg = Redactor.ScrubSecrets(msg ?? "");
            if (msg.Length > 4000) msg = msg.Substring(0, 4000) + "…";
            string level;
            switch (rec.Level ?? 4) { case 1: level = "Critical"; break; case 2: level = "Error"; break; case 3: level = "Warning"; break; case 5: level = "Verbose"; break; default: level = "Info"; break; }
            return new EventItem { Time = rec.TimeCreated ?? DateTime.Now, Channel = channel, Provider = rec.ProviderName, Id = rec.Id, Level = level, RecordId = rec.RecordId ?? 0, Message = msg };
        }

        private static long LastRecordId(string channel)
        {
            var q = new EventLogQuery(channel, PathType.LogName) { ReverseDirection = true };
            using (var r = new EventLogReader(q))
            using (var rec = r.ReadEvent(TimeSpan.FromSeconds(5)))
                return rec?.RecordId ?? 0;
        }

        public static Rec ToRec(EventItem ev) => new Rec
        {
            { "time", ev.Time }, { "channel", ev.Channel }, { "provider", ev.Provider }, { "id", ev.Id }, { "level", ev.Level }, { "record", ev.RecordId }, { "msg", ev.Message },
        };

        private void LoadBookmarks(Engine e)
        {
            try
            {
                var f = BookmarkFile(e);
                if (!File.Exists(f)) return;
                foreach (var line in File.ReadAllLines(f))
                {
                    int eq = line.LastIndexOf('=');
                    if (eq > 0 && long.TryParse(line.Substring(eq + 1), out long v)) _bookmarks[line.Substring(0, eq)] = v;
                }
            }
            catch { }
        }

        private void SaveBookmarks(Engine e)
        {
            try
            {
                Directory.CreateDirectory(Config.StateDir);
                File.WriteAllLines(BookmarkFile(e), _bookmarks.Select(kv => kv.Key + "=" + kv.Value));
            }
            catch { }
        }
    }
}
