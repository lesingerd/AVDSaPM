using System;
using System.Collections.Generic;
using System.Linq;
using AVDSaPM.Core;

namespace AVDSaPM.Collectors
{
    public sealed class LeakSuspect
    {
        public string Name, Metric, Key; public int Pid, SessionId;
        public double Current, Start, SlopePerHour, R2, Minutes;
    }

    public sealed class SystemTrend
    {
        public string Metric, Unit; public double Current, Limit, SlopePerHour, R2, HoursToLimit = double.NaN;
    }

    public sealed class LeakSnapshot
    {
        public DateTime Time;
        public List<LeakSuspect> Suspects = new List<LeakSuspect>();
        public List<SystemTrend> Trends = new List<SystemTrend>();
    }

    /// <summary>
    /// Detects sustained growth per process (private bytes, handles, GDI, USER, threads) and system
    /// wide (commit, pools, handles, atoms, TCP ports), with a projected time to exhaustion.
    /// </summary>
    public sealed class LeakAnalyzer : Collector
    {
        public override string Name => "leaks";
        public override int IntervalSeconds(Config c) => 60;
        public override int InitialDelaySeconds => 60;

        private sealed class Track { public string Name; public int Pid, Sid; public DateTime LastSeen; public readonly Dictionary<string, Series> S = new Dictionary<string, Series>(); }
        private static readonly Dictionary<string, Track> Tracks = new Dictionary<string, Track>();
        private static DateTime _lastObserve = DateTime.MinValue;

        private static readonly (string metric, Func<ProcInfo, double> get, double minSlope, double minGrowth)[] Metrics =
        {
            ("privateMB", p => p.PrivateMB, 50, 40),
            ("handles", p => p.Handles, 500, 400),
            ("gdi", p => p.Gdi, 150, 150),
            ("user", p => p.User, 150, 150),
            ("threads", p => p.Threads, 60, 50),
        };

        /// <summary>Called by the process collector every sample; keeps one point per minute per process.</summary>
        public static void Observe(Engine e, ProcessSnapshot snap)
        {
            var now = DateTime.UtcNow;
            if ((now - _lastObserve).TotalSeconds < 58) return;
            _lastObserve = now;
            lock (Tracks)
            {
                foreach (var p in snap.All)
                {
                    if (p.Pid <= 4) continue;
                    if (!Tracks.TryGetValue(p.Key, out var t))
                    {
                        if (Tracks.Count > 4000) continue; // hard cap on tracked processes
                        t = new Track { Name = p.Name, Pid = p.Pid, Sid = p.SessionId };
                        Tracks[p.Key] = t;
                    }
                    t.LastSeen = now;
                    foreach (var m in Metrics)
                    {
                        double v = m.get(p);
                        if (v < 0) continue;
                        if (!t.S.TryGetValue(m.metric, out var s)) { s = new Series(m.metric, 90); t.S[m.metric] = s; }
                        s.Add(now, v);
                    }
                }
                foreach (var k in Tracks.Where(kv => (now - kv.Value.LastSeen).TotalMinutes > 3).Select(kv => kv.Key).ToList()) Tracks.Remove(k);
            }
        }

        public override void Collect(Engine e)
        {
            var snap = new LeakSnapshot { Time = DateTime.Now };
            lock (Tracks)
            {
                foreach (var kv in Tracks)
                {
                    foreach (var m in Metrics)
                    {
                        if (!kv.Value.S.TryGetValue(m.metric, out var s) || s.Count < 15) continue;
                        var (t, v) = s.Snapshot(TimeSpan.FromMinutes(75));
                        if (v.Length < 15) continue;
                        var (slope, r2, hours) = Stats.Trend(t, v);
                        double growth = v[v.Length - 1] - v[0];
                        if (slope >= m.minSlope && r2 >= 0.8 && growth >= m.minGrowth)
                            snap.Suspects.Add(new LeakSuspect
                            {
                                Key = kv.Key, Name = kv.Value.Name, Pid = kv.Value.Pid, SessionId = kv.Value.Sid, Metric = m.metric,
                                Current = v[v.Length - 1], Start = v[0], SlopePerHour = slope, R2 = r2, Minutes = hours * 60,
                            });
                    }
                }
            }
            snap.Suspects = snap.Suspects.OrderByDescending(s => s.SlopePerHour / Math.Max(1, MetricsMin(s.Metric))).ToList();

            var sys = e.State.System;
            void trend(string series, string label, string unit, double limit)
            {
                if (!e.History.TryGet(series, out var s)) return;
                var (t, v) = s.Snapshot(TimeSpan.FromMinutes(60));
                if (v.Length < 20) return;
                var (slope, r2, hours) = Stats.Trend(t, v);
                var tr = new SystemTrend { Metric = label, Unit = unit, Current = v[v.Length - 1], Limit = limit, SlopePerHour = slope, R2 = r2 };
                if (limit > 0 && slope > 0 && r2 >= 0.6 && hours >= 0.25) tr.HoursToLimit = Math.Max(0, (limit - tr.Current) / slope);
                snap.Trends.Add(tr);
            }
            trend("commitMB", "Commit charge", "MB", sys?.CommitLimitMB ?? 0);
            trend("pagedMB", "Paged pool", "MB", 0);
            trend("nonPagedMB", "Nonpaged pool", "MB", 0);
            trend("handles", "System handles", "", 0);
            trend("threads", "System threads", "", 0);
            trend("atomsGlobal", "Global atoms", "", AtomCollector.Capacity);
            trend("atomsUser", "User atoms (RWM/class/clipboard)", "", AtomCollector.Capacity);
            trend("tcpEphemeral", "TCP ephemeral ports", "", e.State.Tcp?.EphemeralCapacity ?? 16384);
            e.State.Leaks = snap;

            foreach (var tr in snap.Trends.Where(x => !double.IsNaN(x.HoursToLimit)))
            {
                string key = "tte:" + tr.Metric;
                if (tr.HoursToLimit < 1) e.Alerts.Raise(key, AlertSeverity.Critical, "Trend", $"{tr.Metric} projected to exhaust in {tr.HoursToLimit * 60:0} min (+{tr.SlopePerHour:0.#}{tr.Unit}/h)");
                else if (tr.HoursToLimit < 8) e.Alerts.Raise(key, AlertSeverity.Warning, "Trend", $"{tr.Metric} projected to exhaust in {tr.HoursToLimit:0.0} h (+{tr.SlopePerHour:0.#}{tr.Unit}/h)");
                else e.Alerts.Clear(key);
            }
            foreach (var tr in snap.Trends.Where(x => double.IsNaN(x.HoursToLimit))) e.Alerts.Clear("tte:" + tr.Metric);

            var keep = new HashSet<string>();
            foreach (var s in snap.Suspects.Take(10))
            {
                string key = "leak:" + s.Key + ":" + s.Metric;
                keep.Add(key);
                e.Alerts.Raise(key, AlertSeverity.Warning, "Leak",
                    $"{s.Name} (pid {s.Pid}, session {s.SessionId}) {s.Metric} {s.Start:0}→{s.Current:0} (+{s.SlopePerHour:0}/h, R²={s.R2:0.00})");
            }
            e.Alerts.ClearStale("leak:", keep);
            var live = new HashSet<string>(e.State.Processes?.All.Select(p => "guiquota:" + p.Key) ?? Enumerable.Empty<string>());
            e.Alerts.ClearStale("guiquota:", live);

            if (e.OwnsSystemData || e.Role != Role.Agent)
                e.Store.Write("trends", new Rec
                {
                    { "suspects", snap.Suspects.Take(25).Select(s => new Rec { { "name", s.Name }, { "pid", s.Pid }, { "sid", s.SessionId }, { "metric", s.Metric },
                        { "start", s.Start }, { "current", s.Current }, { "perHour", s.SlopePerHour }, { "r2", s.R2 }, { "minutes", s.Minutes } }).ToList() },
                    { "system", snap.Trends.Select(t => new Rec { { "metric", t.Metric }, { "current", t.Current }, { "limit", t.Limit },
                        { "perHour", t.SlopePerHour }, { "r2", t.R2 }, { "hoursToLimit", double.IsNaN(t.HoursToLimit) ? null : (object)t.HoursToLimit } }).ToList() },
                });
        }

        private static double MetricsMin(string metric) => Metrics.First(m => m.metric == metric).minSlope;
    }
}
