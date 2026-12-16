using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using AVDSaPM.Core;

namespace AVDSaPM.Collectors
{
    /// <summary>
    /// Watches the monitor itself: memory, handles, GDI/USER objects, collector health, storage
    /// health. Writes the service heartbeat. Triggers a clean self-restart if AVDSaPM ever leaks.
    /// </summary>
    public sealed class SelfMonitor : Collector
    {
        public override string Name => "self";
        public override int IntervalSeconds(Config c) => 30;
        public override int TimeoutSeconds => 30;
        private int _overLimit;
        public static event Action<string> RestartRequested;

        public override void Collect(Engine e)
        {
            double privMB, wsMB, cpuSec; int handles, threads, pid; uint gdi, user;
            using (var p = Process.GetCurrentProcess())
            {
                privMB = p.PrivateMemorySize64 / 1048576.0; wsMB = p.WorkingSet64 / 1048576.0;
                handles = p.HandleCount; threads = p.Threads.Count; pid = p.Id;
                gdi = Native.GetGuiResources(p.Handle, 0); user = Native.GetGuiResources(p.Handle, 1);
                cpuSec = p.TotalProcessorTime.TotalSeconds;
            }
            var sinks = e.Store.Sinks.ToList();

            var rec = new Rec
            {
                { "pid", pid }, { "uptimeMin", (DateTime.UtcNow - e.StartedUtc).TotalMinutes }, { "privMB", privMB }, { "wsMB", wsMB },
                { "handles", handles }, { "threads", threads }, { "gdi", gdi }, { "user", user }, { "cpuSec", cpuSec },
                { "managedMB", GC.GetTotalMemory(false) / 1048576.0 }, { "gen2", GC.CollectionCount(2) }, { "unhandled", Hardening.UnhandledCount },
                { "uiState", AgentStatus.UiState }, { "uiFailures", AgentStatus.UiFailures }, { "headless", e.Headless },
                { "store", e.Store.Describe() },
                { "collectors", e.Scheduler.Stats.Select(s => new Rec { { "name", s.Name }, { "runs", s.Runs }, { "fail", s.Failures }, { "timeouts", s.Timeouts },
                    { "lastMs", s.LastMs }, { "avgMs", s.AvgMs }, { "maxMs", s.MaxMs }, { "hung", s.Hung }, { "err", s.LastError } }).ToList() },
            };
            e.Store.Write("health", rec);

            // storage health alerts
            var primary = sinks.FirstOrDefault(s => !s.IsShare);
            e.Alerts.Check("store-memory", primary == null, AlertSeverity.Critical, "Data store",
                () => $"No writable local folder - {e.Store.MemoryCount} records buffered in memory");
            e.Alerts.Check("store-failover", primary != null && e.Store.Candidates.Count > 0 && !primary.Root.Equals(e.Store.Candidates[0], StringComparison.OrdinalIgnoreCase),
                AlertSeverity.Warning, "Data store", () => "Writing to fail-over folder " + primary.Root);
            var share = sinks.FirstOrDefault(s => s.IsShare);
            e.Alerts.Check("store-share", share != null && share.State != SinkState.Healthy && share.State != SinkState.Starting, AlertSeverity.Warning, "Data store",
                () => $"Share {share.Root} is {share.State}: {share.LastError} ({share.QueueCount} queued)");

            if (e.Role == Role.Service) WriteServiceHeartbeat(e);

            // self-leak guard
            int maxPriv = e.Config.GetInt("SelfMaxPrivateMB", 100), maxHandles = e.Config.GetInt("SelfMaxHandles", 500);
            bool over = privMB > maxPriv || handles > maxHandles || gdi > 5000 || user > 5000;
            _overLimit = over ? _overLimit + 1 : 0;
            if (_overLimit >= 3)
            {
                var why = $"self limits exceeded: private {privMB:0} MB (max {maxPriv}), handles {handles} (max {maxHandles}), GDI {gdi}, USER {user}";
                Log.Error("self", why + " - restarting");
                e.Store.Write("lifecycle", new Rec { { "event", "self-restart" }, { "reason", why } });
                _overLimit = 0;
                RestartRequested?.Invoke(why);
            }
        }

        private static void WriteServiceHeartbeat(Engine e)
        {
            try
            {
                Directory.CreateDirectory(Config.StateDir);
                File.WriteAllText(Path.Combine(Config.StateDir, "service.json"), new Rec
                {
                    { "ts", DateTime.UtcNow }, { "pid", Process.GetCurrentProcess().Id }, { "version", e.Version },
                    { "dataRoot", e.Store.PrimaryRoot }, { "share", e.Store.ShareRoot },
                }.ToString());
            }
            catch (Exception ex) { Log.Debug("self", "heartbeat: " + ex.Message); }
        }
    }
}
