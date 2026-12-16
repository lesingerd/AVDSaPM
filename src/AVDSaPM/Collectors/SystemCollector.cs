using System;
using System.Runtime.InteropServices;
using AVDSaPM.Core;

namespace AVDSaPM.Collectors
{
    public sealed class SystemSample
    {
        public DateTime Time;
        public double CpuPct, KernelPct, CommitPct, UptimeHours;
        public double TotalPhysMB, AvailPhysMB, CommitMB, CommitLimitMB, CommitPeakMB, PagedMB, NonPagedMB, CacheMB;
        public long Handles, Processes, Threads;
        public int MemLoad, Cpus;
    }

    /// <summary>CPU, memory, commit, kernel pools, handle/thread/process totals. Native APIs only.</summary>
    public sealed class SystemCollector : Collector
    {
        public override string Name => "system";
        public override int IntervalSeconds(Config c) => c.GetInt("SampleSeconds", 1, 300);
        public override int TimeoutSeconds => 20;
        private long _idle, _kernel, _user;

        public override void Collect(Engine e)
        {
            var s = new SystemSample { Time = DateTime.Now, Cpus = Environment.ProcessorCount };
            if (Native.GetSystemTimes(out long idle, out long kernel, out long user))
            {
                if (_kernel != 0)
                {
                    double di = idle - _idle, dk = kernel - _kernel, du = user - _user, total = dk + du;
                    if (total > 0)
                    {
                        s.CpuPct = Math.Max(0, Math.Min(100, (total - di) * 100.0 / total));
                        s.KernelPct = Math.Max(0, Math.Min(100, (dk - di) * 100.0 / total));
                    }
                }
                _idle = idle; _kernel = kernel; _user = user;
            }
            var m = new Native.MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf(typeof(Native.MEMORYSTATUSEX)) };
            if (Native.GlobalMemoryStatusEx(ref m))
            {
                s.MemLoad = (int)m.dwMemoryLoad;
                s.TotalPhysMB = m.ullTotalPhys / 1048576.0;
                s.AvailPhysMB = m.ullAvailPhys / 1048576.0;
            }
            if (Native.GetPerformanceInfo(out var pi, Marshal.SizeOf(typeof(Native.PERFORMANCE_INFORMATION))))
            {
                double page = (double)pi.PageSize.ToUInt64() / 1048576.0;
                s.CommitMB = pi.CommitTotal.ToUInt64() * page;
                s.CommitLimitMB = pi.CommitLimit.ToUInt64() * page;
                s.CommitPeakMB = pi.CommitPeak.ToUInt64() * page;
                s.PagedMB = pi.KernelPaged.ToUInt64() * page;
                s.NonPagedMB = pi.KernelNonpaged.ToUInt64() * page;
                s.CacheMB = pi.SystemCache.ToUInt64() * page;
                s.Handles = pi.HandleCount; s.Processes = pi.ProcessCount; s.Threads = pi.ThreadCount;
                s.CommitPct = s.CommitLimitMB > 0 ? s.CommitMB * 100 / s.CommitLimitMB : 0;
            }
            s.UptimeHours = Native.GetTickCount64() / 3600000.0;
            e.State.System = s;

            var t = DateTime.UtcNow; var h = e.History;
            h.Add("cpu", t, s.CpuPct); h.Add("availMB", t, s.AvailPhysMB); h.Add("commitPct", t, s.CommitPct); h.Add("commitMB", t, s.CommitMB);
            h.Add("pagedMB", t, s.PagedMB); h.Add("nonPagedMB", t, s.NonPagedMB); h.Add("handles", t, s.Handles); h.Add("threads", t, s.Threads);
            h.Add("processes", t, s.Processes);

            var c = e.Config;
            e.Alerts.Threshold("commit", s.CommitPct, c.GetInt("CommitWarnPct"), c.GetInt("CommitCritPct"), "Memory",
                () => $"Commit charge {s.CommitPct:0}% ({s.CommitMB / 1024:0.0} of {s.CommitLimitMB / 1024:0.0} GB)");
            e.Alerts.Check("availmem", s.AvailPhysMB > 0 && s.AvailPhysMB < c.GetInt("AvailableMBWarn"),
                s.AvailPhysMB < c.GetInt("AvailableMBWarn") / 4 ? AlertSeverity.Critical : AlertSeverity.Warning, "Memory",
                () => $"Available physical memory {s.AvailPhysMB:0} MB");

            if (e.OwnsSystemData)
                e.Store.Write("system", new Rec
                {
                    { "cpu", s.CpuPct }, { "kernelCpu", s.KernelPct }, { "memLoad", s.MemLoad }, { "physMB", s.TotalPhysMB }, { "availMB", s.AvailPhysMB },
                    { "commitMB", s.CommitMB }, { "commitLimitMB", s.CommitLimitMB }, { "commitPeakMB", s.CommitPeakMB }, { "commitPct", s.CommitPct },
                    { "pagedMB", s.PagedMB }, { "nonPagedMB", s.NonPagedMB }, { "cacheMB", s.CacheMB },
                    { "handles", s.Handles }, { "threads", s.Threads }, { "processes", s.Processes }, { "uptimeH", s.UptimeHours },
                });
        }
    }
}
