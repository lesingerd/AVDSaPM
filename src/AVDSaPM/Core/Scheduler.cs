using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;

namespace AVDSaPM.Core
{
    public abstract class Collector
    {
        public abstract string Name { get; }
        public virtual int IntervalSeconds(Config c) => 60;
        public virtual int TimeoutSeconds => 60;
        public virtual int InitialDelaySeconds => 0;
        public virtual bool AppliesTo(Engine e) => true;
        public virtual void Init(Engine e) { }
        public abstract void Collect(Engine e);
    }

    public sealed class JobStats
    {
        public string Name; public int IntervalSec, TimeoutSec;
        public long Runs, Failures, Timeouts;
        public double LastMs, AvgMs, MaxMs;
        public DateTime LastRunUtc, RunningSinceUtc;
        public string LastError = "";
        public bool Running => RunningSinceUtc != default;
        public bool Hung;
    }

    /// <summary>
    /// One dedicated thread per collector. A collector that hangs only blocks itself: the watchdog
    /// reports it, and it simply runs again once (if ever) it returns.
    /// </summary>
    public sealed class Scheduler : IDisposable
    {
        private readonly Engine _engine;
        private readonly List<(Collector c, JobStats s, Thread t)> _jobs = new List<(Collector, JobStats, Thread)>();
        private readonly ManualResetEvent _stop = new ManualResetEvent(false);
        private Timer _watchdog;

        public Scheduler(Engine engine) { _engine = engine; }

        public IEnumerable<JobStats> Stats => _jobs.Select(j => j.s);

        public void Add(Collector c)
        {
            if (!c.AppliesTo(_engine)) return;
            var s = new JobStats { Name = c.Name, IntervalSec = Math.Max(1, c.IntervalSeconds(_engine.Config)), TimeoutSec = c.TimeoutSeconds };
            var t = new Thread(() => Loop(c, s)) { IsBackground = true, Name = "col-" + c.Name };
            _jobs.Add((c, s, t));
        }

        public void Start()
        {
            foreach (var j in _jobs) j.t.Start();
            _watchdog = new Timer(_ => Watch(), null, 5000, 5000);
        }

        private void Loop(Collector c, JobStats s)
        {
            try { c.Init(_engine); }
            catch (Exception ex) { s.LastError = "init: " + ex.Message; Log.Error(c.Name, "init failed", ex); }
            if (c.InitialDelaySeconds > 0 && _stop.WaitOne(c.InitialDelaySeconds * 1000)) return;
            var sw = new Stopwatch();
            while (true)
            {
                var start = DateTime.UtcNow;
                s.RunningSinceUtc = start;
                sw.Restart();
                try
                {
                    c.Collect(_engine);
                }
                catch (OutOfMemoryException ex)
                {
                    Hardening.OnOutOfMemory(c.Name, ex);
                    s.Failures++; s.LastError = "OutOfMemory";
                }
                catch (ThreadAbortException) { throw; }
                catch (Exception ex)
                {
                    s.Failures++;
                    s.LastError = ex.GetType().Name + ": " + ex.Message;
                    if (s.Failures <= 5 || s.Failures % 50 == 0) Log.Error(c.Name, "collect failed (#" + s.Failures + ")", ex);
                }
                sw.Stop();
                s.RunningSinceUtc = default;
                if (s.Hung) { s.Hung = false; Log.Warn(c.Name, $"recovered after {sw.Elapsed.TotalSeconds:0}s"); }
                s.Runs++;
                s.LastRunUtc = start;
                s.LastMs = sw.Elapsed.TotalMilliseconds;
                s.MaxMs = Math.Max(s.MaxMs, s.LastMs);
                s.AvgMs = s.Runs == 1 ? s.LastMs : s.AvgMs * 0.9 + s.LastMs * 0.1;
                int waitMs = (int)Math.Max(200, s.IntervalSec * 1000 - sw.ElapsedMilliseconds);
                if (_stop.WaitOne(waitMs)) return;
            }
        }

        private void Watch()
        {
            try
            {
                foreach (var j in _jobs)
                {
                    var s = j.s;
                    var since = s.RunningSinceUtc;
                    if (since == default || s.Hung) continue;
                    if ((DateTime.UtcNow - since).TotalSeconds > s.TimeoutSec)
                    {
                        s.Hung = true; s.Timeouts++;
                        Log.Warn(s.Name, $"collector exceeded timeout ({s.TimeoutSec}s) - still running, other collectors unaffected");
                        _engine.Alerts?.Raise("collector-timeout:" + s.Name, AlertSeverity.Warning, "Self",
                            $"Collector '{s.Name}' hung > {s.TimeoutSec}s (WMI/perf counters/storage may be unresponsive)");
                    }
                }
            }
            catch { }
        }

        public void Dispose()
        {
            _stop.Set();
            _watchdog?.Dispose();
            foreach (var j in _jobs) j.t.Join(500);
        }
    }
}
