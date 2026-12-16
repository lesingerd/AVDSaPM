using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using AVDSaPM.Core;

namespace AVDSaPM.Collectors
{
    public sealed class CounterValue { public string Category, Instance, Counter; public double Value; }

    public sealed class CounterSnapshot
    {
        public DateTime Time;
        public List<CounterValue> Values = new List<CounterValue>();
        public double DiskLatencyMaxMs = double.NaN, SmbLatencyMaxMs = double.NaN, RdpRttMs = double.NaN, InputDelayMaxMs = double.NaN;
        public string DiskLatencyWorst = "", SmbLatencyWorst = "";
        public List<string> MissingCategories = new List<string>();
        public Dictionary<string, double> CategoryMs = new Dictionary<string, double>();
        public IEnumerable<CounterValue> Get(string cat, string counter) => Values.Where(v => v.Category == cat && v.Counter == counter);
    }

    /// <summary>
    /// Performance counters read with one ReadCategory() call per category per tick (cheap even
    /// with many instances). Covers disks, SMB client shares (FSLogix storage), RDP transport and
    /// graphics (RemoteFX), user input delay, memory paging and NICs.
    /// </summary>
    public sealed class CounterCollector : Collector
    {
        public override string Name => "counters";
        public override int IntervalSeconds(Config c) => c.GetInt("CounterSeconds", 2, 600);
        public override int TimeoutSeconds => 60;
        public override int InitialDelaySeconds => 3;

        private static readonly (string cat, string[] counters, int maxInstances)[] Spec =
        {
            ("PhysicalDisk", new[] { "Avg. Disk sec/Read", "Avg. Disk sec/Write", "Avg. Disk sec/Transfer", "Current Disk Queue Length", "Disk Bytes/sec", "Disk Transfers/sec", "% Idle Time" }, 64),
            ("LogicalDisk", new[] { "Free Megabytes", "% Free Space", "Avg. Disk sec/Transfer", "Current Disk Queue Length" }, 64),
            ("SMB Client Shares", new[] { "Avg. sec/Data Request", "Avg. Data Queue Length", "Current Data Queue Length", "Credit Stalls/sec", "Data Bytes/sec", "Data Requests/sec" }, 64),
            ("RemoteFX Network", null, 128),
            ("RemoteFX Graphics", null, 128),
            ("User Input Delay per Session", new[] { "Max Input Delay" }, 256),
            ("User Input Delay per Process", new[] { "Max Input Delay" }, 15),
            ("Terminal Services", null, 4),
            ("System", new[] { "Processor Queue Length", "Context Switches/sec", "System Calls/sec" }, 1),
            ("Memory", new[] { "Pages/sec", "Page Faults/sec", "Pages Input/sec", "Page Reads/sec", "Free System Page Table Entries", "Modified Page List Bytes", "Standby Cache Normal Priority Bytes", "Free & Zero Page List Bytes" }, 1),
            ("Paging File", new[] { "% Usage", "% Usage Peak" }, 16),
            ("Network Interface", new[] { "Bytes Received/sec", "Bytes Sent/sec", "Current Bandwidth", "Output Queue Length", "Packets Received Discarded", "Packets Outbound Errors" }, 16),
            ("Processor Information", new[] { "% Processor Time", "% Privileged Time", "% DPC Time", "% Interrupt Time" }, 1),
        };

        private readonly Dictionary<string, CounterSample> _prev = new Dictionary<string, CounterSample>();
        private readonly Dictionary<string, (bool exists, DateTime checkedUtc)> _exists = new Dictionary<string, (bool, DateTime)>();

        public override void Collect(Engine e)
        {
            var snap = new CounterSnapshot { Time = DateTime.Now };
            var seen = new HashSet<string>();
            foreach (var (cat, counters, maxInst) in Spec)
            {
                if (!_exists.TryGetValue(cat, out var ex) || (DateTime.UtcNow - ex.checkedUtc).TotalMinutes > 10)
                {
                    bool ok;
                    try { ok = PerformanceCounterCategory.Exists(cat); } catch { ok = false; }
                    ex = (ok, DateTime.UtcNow); _exists[cat] = ex;
                }
                if (!ex.exists) { snap.MissingCategories.Add(cat); continue; }
                InstanceDataCollectionCollection data;
                var csw = Stopwatch.StartNew();
                try { data = new PerformanceCounterCategory(cat).ReadCategory(); }
                catch (Exception err) { Log.Debug("counters", cat + ": " + err.Message); continue; }
                finally { snap.CategoryMs[cat] = csw.Elapsed.TotalMilliseconds; }
                var catValues = new List<CounterValue>();
                foreach (InstanceDataCollection idc in data.Values)
                {
                    string counter = idc.CounterName;
                    if (counters != null && !counters.Contains(counter, StringComparer.OrdinalIgnoreCase)) continue;
                    foreach (InstanceData inst in idc.Values)
                    {
                        string iname = inst.InstanceName == "systemdiag" ? "" : inst.InstanceName;
                        if (cat == "Processor Information" && iname != "_Total") continue;
                        string key = cat + "|" + iname + "|" + counter;
                        seen.Add(key);
                        var cur = inst.Sample;
                        double v;
                        try { v = _prev.TryGetValue(key, out var old) ? CounterSample.Calculate(old, cur) : CounterSample.Calculate(cur); }
                        catch { v = double.NaN; }
                        _prev[key] = cur;
                        if (double.IsNaN(v) || double.IsInfinity(v)) continue;
                        catValues.Add(new CounterValue { Category = cat, Instance = iname, Counter = counter, Value = v });
                    }
                }
                if (cat == "User Input Delay per Process")
                    catValues = catValues.Where(c => c.Value > 0).OrderByDescending(c => c.Value).Take(maxInst).ToList();
                snap.Values.AddRange(catValues);
            }
            foreach (var k in _prev.Keys.Where(k => !seen.Contains(k)).ToList()) _prev.Remove(k);

            // Derived headline values
            var disk = snap.Values.Where(v => v.Category == "PhysicalDisk" && v.Instance != "_Total" && (v.Counter == "Avg. Disk sec/Read" || v.Counter == "Avg. Disk sec/Write")).ToList();
            if (disk.Count > 0) { var w = disk.OrderByDescending(v => v.Value).First(); snap.DiskLatencyMaxMs = w.Value * 1000; snap.DiskLatencyWorst = w.Instance + " " + w.Counter; }
            var smb = snap.Values.Where(v => v.Category == "SMB Client Shares" && v.Counter == "Avg. sec/Data Request" && v.Instance != "_Total").ToList();
            if (smb.Count > 0) { var w = smb.OrderByDescending(v => v.Value).First(); snap.SmbLatencyMaxMs = w.Value * 1000; snap.SmbLatencyWorst = w.Instance; }
            var rtt = snap.Values.Where(v => v.Category == "RemoteFX Network" && (v.Counter == "Current TCP RTT" || v.Counter == "Current UDP RTT") && v.Value > 0).ToList();
            if (rtt.Count > 0) snap.RdpRttMs = rtt.Max(v => v.Value);
            var delay = snap.Values.Where(v => v.Category == "User Input Delay per Session" && v.Instance != "Max" && v.Instance != "Average").ToList();
            if (delay.Count > 0) snap.InputDelayMaxMs = delay.Max(v => v.Value);
            e.State.Counters = snap;

            var t = DateTime.UtcNow;
            e.History.Add("diskLatencyMs", t, snap.DiskLatencyMaxMs);
            e.History.Add("smbLatencyMs", t, snap.SmbLatencyMaxMs);
            e.History.Add("rdpRttMs", t, snap.RdpRttMs);
            e.History.Add("inputDelayMs", t, snap.InputDelayMaxMs);

            var c = e.Config;
            double dw = c.GetInt("DiskLatencyWarnMs"), sw = c.GetInt("SmbLatencyWarnMs"), rw = c.GetInt("RdpRttWarnMs"), iw = c.GetInt("InputDelayWarnMs");
            e.Alerts.Threshold("disk-latency", snap.DiskLatencyMaxMs, dw, dw * 4, "Storage", () => $"Disk latency {snap.DiskLatencyMaxMs:0} ms ({snap.DiskLatencyWorst})");
            e.Alerts.Threshold("smb-latency", snap.SmbLatencyMaxMs, sw, sw * 4, "FSLogix storage", () => $"SMB share latency {snap.SmbLatencyMaxMs:0} ms ({snap.SmbLatencyWorst})");
            e.Alerts.Threshold("rdp-rtt", snap.RdpRttMs, rw, rw * 2.5, "RDP", () => $"RDP round-trip {snap.RdpRttMs:0} ms");
            e.Alerts.Threshold("input-delay", snap.InputDelayMaxMs, iw, iw * 4, "RDP", () => $"User input delay {snap.InputDelayMaxMs:0} ms");
            var skipped = snap.Values.Where(v => v.Category == "RemoteFX Graphics" && v.Counter.IndexOf("Insufficient Server", StringComparison.OrdinalIgnoreCase) >= 0 && v.Value > 5).ToList();
            e.Alerts.Check("rfx-server", skipped.Count > 0, AlertSeverity.Warning, "RDP", () => $"RDP frames skipped (insufficient server resources) {skipped.Max(v => v.Value):0}/s on {skipped.Count} session(s)");

            if (!e.OwnsSystemData && e.Role == Role.Agent) return;
            var nested = new Rec();
            foreach (var g in snap.Values.GroupBy(v => v.Category))
            {
                var byInst = new Rec();
                foreach (var gi in g.GroupBy(v => v.Instance))
                {
                    var r = new Rec();
                    foreach (var v in gi) r.Add(v.Counter, v.Value);
                    byInst.Add(gi.Key.Length == 0 ? "_" : gi.Key, r);
                }
                nested.Add(g.Key, byInst);
            }
            e.Store.Write("counters", nested);
        }
    }
}
