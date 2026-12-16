using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using AVDSaPM.Core;

namespace AVDSaPM.Collectors
{
    public sealed class ProcInfo
    {
        public int Pid, ParentPid, SessionId, Threads, Handles;
        public string Name;
        public long CreateTime;              // FILETIME, used with Pid as identity
        public double CpuPct, PrivateMB, WorkingSetMB, PeakPrivateMB, PagedPoolKB, NonPagedPoolKB, ReadKBs, WriteKBs;
        public long CpuTime100ns;
        public int Gdi = -1, User = -1;      // -1 = not accessible
        public string Services;              // svchost etc: hosted service names
        public string Key => Pid + ":" + CreateTime;
        public DateTime Started => CreateTime > 0 ? DateTime.FromFileTime(CreateTime) : DateTime.MinValue;
    }

    public sealed class SessionAggregate
    {
        public int SessionId, Processes, Handles, Threads, Gdi, User;
        public double CpuPct, PrivateMB, WorkingSetMB;
    }

    public sealed class ProcessSnapshot
    {
        public DateTime Time;
        public List<ProcInfo> All = new List<ProcInfo>();
        public List<SessionAggregate> Sessions = new List<SessionAggregate>();
    }

    /// <summary>
    /// Whole process table from one NtQuerySystemInformation call (no per-process open, works for
    /// every session without admin), plus GDI/USER object counts where accessible.
    /// </summary>
    public sealed class ProcessCollector : Collector
    {
        public override string Name => "processes";
        public override int IntervalSeconds(Config c) => c.GetInt("SampleSeconds", 1, 300);
        public override int TimeoutSeconds => 30;

        private Dictionary<string, (long cpu, long rd, long wr, DateTime t)> _prev = new Dictionary<string, (long, long, long, DateTime)>();
        private readonly Dictionary<string, (int gdi, int user)> _gui = new Dictionary<string, (int, int)>();
        private DateTime _lastGui = DateTime.MinValue, _lastTopWrite = DateTime.MinValue, _lastFullWrite = DateTime.MinValue;
        private IntPtr _buf = IntPtr.Zero; private int _bufSize = 1 << 20;

        public static List<ProcInfo> ReadRaw(ref IntPtr buf, ref int size)
        {
            var list = new List<ProcInfo>(400);
            for (int attempt = 0; attempt < 6; attempt++)
            {
                if (buf == IntPtr.Zero) buf = Marshal.AllocHGlobal(size);
                int st = Native.NtQuerySystemInformation(Native.SystemProcessInformation, buf, size, out int need);
                if (st == Native.STATUS_INFO_LENGTH_MISMATCH)
                {
                    Marshal.FreeHGlobal(buf); buf = IntPtr.Zero;
                    size = Math.Max(size * 2, need + 65536);
                    continue;
                }
                if (st != 0) throw new InvalidOperationException("NtQuerySystemInformation 0x" + st.ToString("X8"));
                long offset = 0;
                while (true)
                {
                    var p = new IntPtr(buf.ToInt64() + offset);
                    var spi = (Native.SYSTEM_PROCESS_INFORMATION)Marshal.PtrToStructure(p, typeof(Native.SYSTEM_PROCESS_INFORMATION));
                    string name = spi.ImageName.Buffer != IntPtr.Zero ? Marshal.PtrToStringUni(spi.ImageName.Buffer, spi.ImageName.Length / 2) : (spi.UniqueProcessId == IntPtr.Zero ? "Idle" : "System");
                    list.Add(new ProcInfo
                    {
                        Pid = spi.UniqueProcessId.ToInt32(), ParentPid = spi.InheritedFromUniqueProcessId.ToInt32(), Name = name,
                        SessionId = (int)spi.SessionId, Threads = (int)spi.NumberOfThreads, Handles = (int)spi.HandleCount,
                        CreateTime = spi.CreateTime, CpuTime100ns = spi.UserTime + spi.KernelTime,
                        PrivateMB = spi.PagefileUsage.ToUInt64() / 1048576.0, PeakPrivateMB = spi.PeakPagefileUsage.ToUInt64() / 1048576.0,
                        WorkingSetMB = spi.WorkingSetSize.ToUInt64() / 1048576.0,
                        PagedPoolKB = spi.QuotaPagedPoolUsage.ToUInt64() / 1024.0, NonPagedPoolKB = spi.QuotaNonPagedPoolUsage.ToUInt64() / 1024.0,
                        ReadKBs = spi.ReadTransferCount, WriteKBs = spi.WriteTransferCount, // raw totals; converted to rates below
                    });
                    if (spi.NextEntryOffset == 0) break;
                    offset += spi.NextEntryOffset;
                }
                return list;
            }
            throw new InvalidOperationException("process table did not fit after retries");
        }

        public override void Collect(Engine e)
        {
            var now = DateTime.UtcNow;
            var list = ReadRaw(ref _buf, ref _bufSize);
            if (_bufSize > 64 << 20) { Marshal.FreeHGlobal(_buf); _buf = IntPtr.Zero; _bufSize = 1 << 20; }
            int cpus = Environment.ProcessorCount;
            var next = new Dictionary<string, (long, long, long, DateTime)>(list.Count);
            foreach (var p in list)
            {
                long rd = (long)p.ReadKBs, wr = (long)p.WriteKBs;
                p.ReadKBs = p.WriteKBs = 0;
                if (_prev.TryGetValue(p.Key, out var old))
                {
                    double secs = (now - old.t).TotalSeconds;
                    if (secs > 0)
                    {
                        p.CpuPct = Math.Max(0, (p.CpuTime100ns - old.cpu) / (secs * 1e7 * cpus) * 100);
                        p.ReadKBs = Math.Max(0, (rd - old.rd) / 1024.0 / secs);
                        p.WriteKBs = Math.Max(0, (wr - old.wr) / 1024.0 / secs);
                    }
                }
                next[p.Key] = (p.CpuTime100ns, rd, wr, now);
            }
            _prev = next;

            // GDI / USER objects: every 30 s (one OpenProcess per process).
            if ((now - _lastGui).TotalSeconds >= 30)
            {
                _lastGui = now;
                _gui.Clear();
                foreach (var p in list)
                {
                    if (p.Pid <= 4) continue;
                    var h = Native.OpenProcess(Native.PROCESS_QUERY_LIMITED_INFORMATION, false, p.Pid);
                    if (h == IntPtr.Zero) continue;
                    try { _gui[p.Key] = ((int)Native.GetGuiResources(h, 0), (int)Native.GetGuiResources(h, 1)); }
                    finally { Native.CloseHandle(h); }
                }
            }
            var svcMap = e.State.Services?.ByPid;
            foreach (var p in list)
            {
                if (_gui.TryGetValue(p.Key, out var g)) { p.Gdi = g.gdi; p.User = g.user; }
                if (svcMap != null && svcMap.TryGetValue(p.Pid, out var names)) p.Services = names;
            }

            var snap = new ProcessSnapshot { Time = DateTime.Now, All = list };
            snap.Sessions = list.GroupBy(p => p.SessionId).Select(g => new SessionAggregate
            {
                SessionId = g.Key, Processes = g.Count(), Handles = g.Sum(p => p.Handles), Threads = g.Sum(p => p.Threads),
                Gdi = g.Where(p => p.Gdi > 0).Sum(p => p.Gdi), User = g.Where(p => p.User > 0).Sum(p => p.User),
                CpuPct = g.Sum(p => p.CpuPct), PrivateMB = g.Sum(p => p.PrivateMB), WorkingSetMB = g.Sum(p => p.WorkingSetMB),
            }).OrderBy(s => s.SessionId).ToList();
            e.State.Processes = snap;
            ProcessNameCache.Update(snap.All);
            LeakAnalyzer.Observe(e, snap);

            // Per-process GDI/USER quota (default 10 000 each) - a process at the quota breaks its UI.
            foreach (var p in list.Where(p => p.Gdi >= 8000 || p.User >= 8000))
                e.Alerts.Raise("guiquota:" + p.Key, p.Gdi >= 9500 || p.User >= 9500 ? AlertSeverity.Critical : AlertSeverity.Warning, "Process",
                    $"{p.Name} (pid {p.Pid}, session {p.SessionId}) GDI={p.Gdi} USER={p.User} - near the 10 000 per-process limit");

            if (!e.OwnsSystemData && e.Role == Role.Agent) return;
            int topN = e.Config.GetInt("ProcessTopN", 1, 200);
            if ((now - _lastTopWrite).TotalSeconds >= e.Config.GetInt("ProcessWriteSeconds", 5, 3600))
            {
                _lastTopWrite = now;
                var top = new HashSet<ProcInfo>();
                foreach (var sel in new Func<ProcInfo, double>[] { p => p.CpuPct, p => p.PrivateMB, p => p.Handles, p => p.Gdi, p => p.User, p => p.ReadKBs + p.WriteKBs })
                    foreach (var p in list.OrderByDescending(sel).Take(topN)) top.Add(p);
                e.Store.Write("process", new Rec { { "kind", "top" }, { "count", list.Count }, { "procs", top.Select(ToRec).ToList() } });
                e.Store.Write("session-agg", new Rec { { "sessions", snap.Sessions.Select(s => new Rec {
                    { "id", s.SessionId }, { "procs", s.Processes }, { "cpu", s.CpuPct }, { "privMB", s.PrivateMB }, { "wsMB", s.WorkingSetMB },
                    { "handles", s.Handles }, { "threads", s.Threads }, { "gdi", s.Gdi }, { "user", s.User } }).ToList() } });
            }
            if ((now - _lastFullWrite).TotalMinutes >= e.Config.GetInt("FullProcessListMinutes", 1, 1440))
            {
                _lastFullWrite = now;
                e.Store.Write("process", new Rec { { "kind", "full" }, { "count", list.Count }, { "procs", list.Select(ToRec).ToList() } });
            }
        }

        public static Rec ToRec(ProcInfo p) => new Rec
        {
            { "pid", p.Pid }, { "ppid", p.ParentPid }, { "name", p.Name }, { "sid", p.SessionId }, { "cpu", p.CpuPct },
            { "privMB", p.PrivateMB }, { "wsMB", p.WorkingSetMB }, { "handles", p.Handles }, { "threads", p.Threads },
            { "gdi", p.Gdi }, { "user", p.User }, { "rdKBs", p.ReadKBs }, { "wrKBs", p.WriteKBs },
            { "start", p.CreateTime > 0 ? (object)p.Started : null }, { "svc", p.Services },
        };
    }
}
