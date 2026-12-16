using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;

namespace AVDSaPM.Core
{
    public sealed class Line
    {
        public string Stream;     // file stream name, or "@file:<name>" for whole-file writes
        public DateTime Time;     // local time, used for the file name
        public string Text;       // one JSON line (no newline) or full file content
    }

    public enum SinkState { Starting, Healthy, Failing, Stalled, Retired }

    /// <summary>
    /// One output location with its own writer thread and bounded queue. Opens, appends and
    /// closes per batch so no handle is held on a disk/share that may disappear.
    /// </summary>
    public sealed class Sink
    {
        public string Name { get; }
        public string Root { get; }
        public bool IsShare { get; }
        public volatile SinkState State = SinkState.Starting;
        public string LastError = "";
        public DateTime LastSuccessUtc, LastErrorUtc;
        public long Written, Dropped, Errors;
        public int QueueCount { get { lock (_q) return _q.Count; } }
        public long BusySinceTicks => Interlocked.Read(ref _busySince);

        private readonly LinkedList<Line> _q = new LinkedList<Line>();
        private readonly int _cap;
        private readonly AutoResetEvent _signal = new AutoResetEvent(false);
        private readonly Thread _thread;
        private readonly DataStore _owner;
        private long _busySince;
        private int _failures;
        private DateTime _nextTryUtc = DateTime.MinValue;
        private volatile bool _stop;

        public Sink(DataStore owner, string name, string root, bool isShare, int cap)
        {
            _owner = owner; Name = name; Root = root; IsShare = isShare; _cap = cap;
            _thread = new Thread(Loop) { IsBackground = true, Name = "sink-" + name, Priority = ThreadPriority.AboveNormal };
            _thread.Start();
        }

        public void Enqueue(Line l)
        {
            lock (_q)
            {
                _q.AddLast(l);
                while (_q.Count > _cap) { _q.RemoveFirst(); Dropped++; }
            }
            _signal.Set();
        }

        /// <summary>Stops the sink and hands back everything still queued (for failover).</summary>
        public List<Line> Retire()
        {
            State = SinkState.Retired;
            _stop = true;
            _signal.Set();
            lock (_q) { var l = _q.ToList(); _q.Clear(); return l; }
        }

        public void Stop(TimeSpan flushWait)
        {
            var until = DateTime.UtcNow + flushWait;
            while (DateTime.UtcNow < until && QueueCount > 0 && State == SinkState.Healthy) Thread.Sleep(50);
            _stop = true; _signal.Set();
        }

        private void Loop()
        {
            var batch = new List<Line>(512);
            while (!_stop)
            {
                _signal.WaitOne(1000);
                if (_stop) break;
                if (DateTime.UtcNow < _nextTryUtc) continue;
                batch.Clear();
                lock (_q) { while (_q.Count > 0 && batch.Count < 2000) { batch.Add(_q.First.Value); _q.RemoveFirst(); } }
                if (batch.Count == 0) continue;
                try
                {
                    Interlocked.Exchange(ref _busySince, DateTime.UtcNow.Ticks);
                    WriteBatch(batch);
                    Interlocked.Exchange(ref _busySince, 0);
                    Written += batch.Count;
                    _failures = 0;
                    LastSuccessUtc = DateTime.UtcNow;
                    if (State != SinkState.Retired) State = SinkState.Healthy;
                    lock (_q) if (_q.Count > 0) _signal.Set();
                }
                catch (Exception ex)
                {
                    Interlocked.Exchange(ref _busySince, 0);
                    Errors++; _failures++;
                    LastError = ex.GetType().Name + ": " + ex.Message;
                    LastErrorUtc = DateTime.UtcNow;
                    if (State == SinkState.Retired) { _owner.Reroute(batch, this); break; }
                    State = SinkState.Failing;
                    // put the batch back at the front, preserving order
                    lock (_q)
                    {
                        for (int i = batch.Count - 1; i >= 0; i--) _q.AddFirst(batch[i]);
                        while (_q.Count > _cap) { _q.RemoveFirst(); Dropped++; }
                    }
                    int backoff = Math.Min(300, 5 * (1 << Math.Min(6, _failures - 1)));
                    _nextTryUtc = DateTime.UtcNow.AddSeconds(backoff);
                    _owner.OnSinkFailure(this, ex);
                }
            }
            // retired while a write was in flight: hand back anything left
            if (State == SinkState.Retired) { var rest = Retire(); if (rest.Count > 0) _owner.Reroute(rest, this); }
        }

        private void WriteBatch(List<Line> batch)
        {
            if (!_owner.HasFreeSpace(Root)) throw new IOException("free space below MinFreeMB");
            foreach (var group in batch.GroupBy(l => _owner.PathFor(Root, l)))
            {
                string path = group.Key;
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                var first = group.First();
                if (first.Stream.StartsWith("@file:", StringComparison.Ordinal))
                {
                    var bytes = Encoding.UTF8.GetBytes(first.Text);
                    using (var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete, 4096))
                    { fs.Write(bytes, 0, bytes.Length); fs.Flush(true); }
                    continue;
                }
                var sb = new StringBuilder(group.Sum(l => l.Text.Length + 2));
                foreach (var l in group) sb.Append(l.Text).Append("\r\n");
                var data = Encoding.UTF8.GetBytes(sb.ToString());
                using (var fs = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete, 4096))
                { fs.Write(data, 0, data.Length); fs.Flush(true); }
            }
        }

        public Rec Describe() => new Rec
        {
            { "name", Name }, { "root", Root }, { "share", IsShare }, { "state", State.ToString() },
            { "queued", QueueCount }, { "written", Written }, { "dropped", Dropped }, { "errors", Errors },
            { "lastError", LastError }, { "lastSuccessUtc", LastSuccessUtc == default ? null : (object)LastSuccessUtc },
        };
    }

    /// <summary>
    /// Durable JSON-lines store. Primary local sink with a fail-over chain of candidate folders,
    /// an independent network share mirror, and an in-memory buffer when everything is down.
    /// </summary>
    public sealed class DataStore : IDisposable
    {
        public string Role { get; }
        public string Host { get; } = Environment.MachineName;
        private readonly Config _cfg;
        private readonly List<string> _candidates;
        private int _candidateIndex = -1;
        private volatile Sink _primary;
        private volatile Sink _share;
        private readonly LinkedList<Line> _memory = new LinkedList<Line>();
        private const int MemoryCap = 50000;
        public long MemoryDropped;
        private readonly Timer _monitor;
        private readonly object _gate = new object();
        private DateTime _lastPrune = DateTime.MinValue, _lastPreferredProbe = DateTime.UtcNow;
        private readonly long _minFreeBytes;
        private readonly int _writeTimeoutSec;
        private bool _disposed;
        public event Action<string> Notice;

        public DataStore(Config cfg, string role)
        {
            _cfg = cfg; Role = role;
            _minFreeBytes = cfg.GetInt("MinFreeMB", 10) * 1024L * 1024L;
            _writeTimeoutSec = cfg.GetInt("WriteTimeoutSeconds", 2, 600);
            _candidates = BuildCandidates(cfg);
            ActivateNextPrimary(0);
            if (!string.IsNullOrWhiteSpace(cfg.SharePath)) SetShare(cfg.SharePath);
            _monitor = new Timer(_ => SafeMonitor(), null, 2000, 2000);
        }

        public static List<string> BuildCandidates(Config cfg)
        {
            var l = new List<string>();
            void add(string p) { if (!string.IsNullOrWhiteSpace(p) && !l.Any(x => x.Equals(p, StringComparison.OrdinalIgnoreCase))) l.Add(p); }
            add(cfg.Get("DataRoot"));
            add(Path.Combine(Config.ProgramDataDir, "data"));
            add(Path.Combine(Config.ExeDir, "data"));
            try
            {
                var sysDrive = Path.GetPathRoot(Environment.SystemDirectory);
                foreach (var d in DriveInfo.GetDrives())
                {
                    try
                    {
                        if (d.DriveType == DriveType.Fixed && d.IsReady && !d.Name.Equals(sysDrive, StringComparison.OrdinalIgnoreCase))
                            add(Path.Combine(d.Name, "AVDSaPM", "data"));
                    }
                    catch { }
                }
            }
            catch { }
            add(Path.Combine(Path.GetTempPath(), "AVDSaPM", "data"));
            return l;
        }

        public string PrimaryRoot => _primary?.Root;
        public string ShareRoot => _share?.Root;
        public IEnumerable<Sink> Sinks { get { var p = _primary; var s = _share; if (p != null) yield return p; if (s != null) yield return s; } }
        public int MemoryCount { get { lock (_memory) return _memory.Count; } }
        public IReadOnlyList<string> Candidates => _candidates;

        public void SetShare(string path)
        {
            var old = _share;
            _share = string.IsNullOrWhiteSpace(path) ? null : new Sink(this, "share", path.Trim(), true, 20000);
            old?.Retire();
        }

        public void Write(string stream, Rec rec, DateTime? local = null)
        {
            if (_disposed) return;
            var t = local ?? DateTime.Now;
            var full = new Rec { { "ts", t.ToString("o", CultureInfo.InvariantCulture) }, { "host", Host }, { "role", Role }, { "stream", stream } };
            foreach (var kv in rec) full.Add(kv.Key, kv.Value);
            string json;
            try { json = Json.Serialize(full); }
            catch (Exception ex) { json = Json.Serialize(new Rec { { "ts", t.ToString("o") }, { "stream", stream }, { "serializeError", ex.Message } }); }
            Enqueue(new Line { Stream = stream, Time = t, Text = json });
        }

        /// <summary>Writes a complete text file (reports, dumps) to every sink.</summary>
        public void WriteFile(string fileName, string content)
        {
            Enqueue(new Line { Stream = "@file:" + fileName, Time = DateTime.Now, Text = content });
        }

        private void Enqueue(Line l)
        {
            var p = _primary;
            if (p != null && p.State != SinkState.Retired) p.Enqueue(l);
            else lock (_memory) { _memory.AddLast(l); while (_memory.Count > MemoryCap) { _memory.RemoveFirst(); MemoryDropped++; } }
            _share?.Enqueue(l);
        }

        internal string PathFor(string root, Line l)
        {
            var day = Path.Combine(root, Host, l.Time.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
            if (l.Stream.StartsWith("@file:", StringComparison.Ordinal)) return Path.Combine(day, l.Stream.Substring(6));
            return Path.Combine(day, Role + "-" + l.Stream + "-" + l.Time.ToString("HH", CultureInfo.InvariantCulture) + ".jsonl");
        }

        internal bool HasFreeSpace(string root)
        {
            try
            {
                string probe = Directory.Exists(root) ? root : Path.GetPathRoot(root);
                if (!string.IsNullOrEmpty(probe) && Native.GetDiskFreeSpaceEx(probe, out ulong avail, out _, out _))
                    return (long)avail > _minFreeBytes;
            }
            catch { }
            return true; // unknown: let the write attempt decide
        }

        internal void OnSinkFailure(Sink s, Exception ex)
        {
            Notice?.Invoke($"sink {s.Name} ({s.Root}) write failed: {ex.Message}");
        }

        /// <summary>Lines handed back by a retired sink go to the current primary / memory.</summary>
        internal void Reroute(List<Line> lines, Sink from)
        {
            if (from.IsShare) return; // share mirror is best effort; local copy already exists
            foreach (var l in lines)
            {
                var p = _primary;
                if (p != null && p != from && p.State != SinkState.Retired) p.Enqueue(l);
                else lock (_memory) { _memory.AddLast(l); while (_memory.Count > MemoryCap) { _memory.RemoveFirst(); MemoryDropped++; } }
            }
        }

        private bool Probe(string root)
        {
            // Probe on a worker with a timeout so a hung volume cannot block us.
            bool ok = false;
            var th = new Thread(() =>
            {
                try
                {
                    Directory.CreateDirectory(root);
                    var f = Path.Combine(root, ".probe-" + Role + "-" + Environment.MachineName);
                    File.WriteAllText(f, DateTime.UtcNow.ToString("o"));
                    File.Delete(f);
                    ok = HasFreeSpace(root);
                }
                catch { ok = false; }
            }) { IsBackground = true, Name = "probe" };
            th.Start();
            return th.Join(TimeSpan.FromSeconds(_writeTimeoutSec)) && ok;
        }

        private void ActivateNextPrimary(int startIndex)
        {
            lock (_gate)
            {
                for (int i = startIndex; i < _candidates.Count; i++)
                {
                    if (!Probe(_candidates[i])) { Log.Warn("store", "data folder not usable: " + _candidates[i]); continue; }
                    var old = _primary;
                    _candidateIndex = i;
                    var sink = new Sink(this, "local", _candidates[i], false, 100000);
                    _primary = sink;
                    // move anything queued on the old sink, then the memory buffer, in order
                    if (old != null) foreach (var l in old.Retire()) sink.Enqueue(l);
                    List<Line> mem;
                    lock (_memory) { mem = _memory.ToList(); _memory.Clear(); }
                    foreach (var l in mem) sink.Enqueue(l);
                    Log.Info("store", "local data folder: " + _candidates[i] + (i > 0 ? " (fail-over #" + i + ")" : ""));
                    Notice?.Invoke("Writing data to " + _candidates[i]);
                    return;
                }
                var prev = _primary;
                _primary = null;
                _candidateIndex = _candidates.Count;
                if (prev != null)
                {
                    var rest = prev.Retire();
                    lock (_memory) foreach (var l in rest) _memory.AddLast(l);
                }
                Log.Error("store", "no local data folder is writable; buffering in memory");
                Notice?.Invoke("No writable local folder - buffering in memory");
            }
        }

        private void SafeMonitor()
        {
            try { MonitorTick(); } catch (Exception ex) { Log.Error("store", "monitor", ex); }
        }

        private void MonitorTick()
        {
            if (_disposed) return;
            var p = _primary;
            if (p != null)
            {
                long busy = p.BusySinceTicks;
                bool stalled = busy != 0 && (DateTime.UtcNow.Ticks - busy) > TimeSpan.FromSeconds(_writeTimeoutSec).Ticks;
                bool failing = p.State == SinkState.Failing && (DateTime.UtcNow - p.LastSuccessUtc).TotalSeconds > Math.Max(30, _writeTimeoutSec * 3);
                if (stalled || failing)
                {
                    if (stalled) p.State = SinkState.Stalled;
                    Log.Warn("store", $"primary {p.Root} {(stalled ? "stalled" : "failing")} ({p.LastError}); failing over");
                    ActivateNextPrimary(_candidateIndex + 1);
                }
            }
            else if ((DateTime.UtcNow - _lastPreferredProbe).TotalSeconds > 60)
            {
                _lastPreferredProbe = DateTime.UtcNow;
                ActivateNextPrimary(0);
            }

            // Periodically try to move back to a preferred (earlier) folder.
            if (_primary != null && _candidateIndex > 0 && (DateTime.UtcNow - _lastPreferredProbe).TotalMinutes > 5)
            {
                _lastPreferredProbe = DateTime.UtcNow;
                for (int i = 0; i < _candidateIndex; i++)
                    if (Probe(_candidates[i])) { Log.Info("store", "preferred folder recovered: " + _candidates[i]); ActivateNextPrimary(i); break; }
            }

            var sh = _share;
            if (sh != null && sh.BusySinceTicks != 0 && (DateTime.UtcNow.Ticks - sh.BusySinceTicks) > TimeSpan.FromSeconds(_writeTimeoutSec * 3).Ticks && sh.State != SinkState.Stalled)
            {
                sh.State = SinkState.Stalled;
                Log.Warn("store", "share write stalled: " + sh.Root);
            }

            if ((DateTime.Now - _lastPrune).TotalMinutes > 60)
            {
                _lastPrune = DateTime.Now;
                var t = new Thread(Prune) { IsBackground = true, Name = "prune", Priority = ThreadPriority.BelowNormal };
                t.Start();
            }
        }

        private void Prune()
        {
            try
            {
                var p = _primary;
                if (p != null) PruneRoot(p.Root, _cfg.GetInt("RetentionDays", 1), _cfg.GetInt("MaxLocalMB", 50));
                var s = _share;
                int sd = _cfg.GetInt("ShareRetentionDays", 0);
                if (s != null && sd > 0) PruneRoot(s.Root, sd, 0);
            }
            catch (Exception ex) { Log.Warn("store", "prune failed: " + ex.Message); }
        }

        private void PruneRoot(string root, int days, int maxMb)
        {
            var hostDir = Path.Combine(root, Host);
            if (!Directory.Exists(hostDir)) return;
            var cutoff = DateTime.Now.Date.AddDays(-days);
            foreach (var d in Directory.GetDirectories(hostDir))
            {
                if (DateTime.TryParseExact(Path.GetFileName(d), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt) && dt < cutoff)
                {
                    try { Directory.Delete(d, true); Log.Info("store", "pruned " + d); } catch { }
                }
            }
            if (maxMb <= 0) return;
            var files = new DirectoryInfo(hostDir).GetFiles("*", SearchOption.AllDirectories).OrderBy(f => f.LastWriteTimeUtc).ToList();
            long total = files.Sum(f => f.Length), cap = maxMb * 1024L * 1024L;
            foreach (var f in files)
            {
                if (total <= cap) break;
                if ((DateTime.UtcNow - f.LastWriteTimeUtc).TotalHours < 2) break; // never delete active files
                try { total -= f.Length; f.Delete(); } catch { }
            }
        }

        public Rec Describe()
        {
            var r = new Rec { { "candidates", _candidates }, { "candidateIndex", _candidateIndex }, { "memoryBuffered", MemoryCount }, { "memoryDropped", MemoryDropped } };
            r.Add("sinks", Sinks.Select(s => s.Describe()).ToList());
            return r;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _monitor.Dispose();
            _primary?.Stop(TimeSpan.FromSeconds(5));
            _share?.Stop(TimeSpan.FromSeconds(5));
            _disposed = true;
        }
    }
}
