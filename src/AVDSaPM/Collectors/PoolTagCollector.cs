using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using AVDSaPM.Core;

namespace AVDSaPM.Collectors
{
    public sealed class PoolTag { public string Tag; public double PagedMB, NonPagedMB, PagedDeltaMB, NonPagedDeltaMB; public long PagedAllocsOutstanding, NonPagedAllocsOutstanding; }

    public sealed class PoolSnapshot { public DateTime Time; public List<PoolTag> TopPaged = new List<PoolTag>(), TopNonPaged = new List<PoolTag>(), TopGrowth = new List<PoolTag>(); public string Error; }

    /// <summary>
    /// Kernel pool usage by tag (what poolmon shows). Identifies driver leaks - e.g. FSLogix
    /// (frx*), filter drivers, SMB redirector - that grow paged / nonpaged pool over days.
    /// </summary>
    public sealed class PoolTagCollector : Collector
    {
        public override string Name => "pooltags";
        public override int IntervalSeconds(Config c) => c.GetInt("SlowSeconds", 10, 3600);
        public override int TimeoutSeconds => 30;
        public override int InitialDelaySeconds => 8;
        public override bool AppliesTo(Engine e) => e.Role != Role.Agent;

        private readonly Queue<(DateTime t, Dictionary<string, (double p, double np)> v)> _baselines = new Queue<(DateTime, Dictionary<string, (double, double)>)>();
        private DateTime _lastBaseline = DateTime.MinValue;

        public static Dictionary<string, PoolTag> Read()
        {
            int size = 512 * 1024;
            for (int attempt = 0; attempt < 5; attempt++)
            {
                IntPtr buf = Marshal.AllocHGlobal(size);
                try
                {
                    int st = Native.NtQuerySystemInformation(Native.SystemPoolTagInformation, buf, size, out int need);
                    if (st == Native.STATUS_INFO_LENGTH_MISMATCH) { size = Math.Max(size * 2, need + 4096); continue; }
                    if (st != 0) throw new InvalidOperationException("NtQuerySystemInformation(PoolTag) 0x" + st.ToString("X8"));
                    int count = Marshal.ReadInt32(buf);
                    bool x64 = IntPtr.Size == 8;
                    int start = x64 ? 8 : 4, entry = x64 ? 40 : 28;
                    var d = new Dictionary<string, PoolTag>(count);
                    var tb = new byte[4];
                    for (int i = 0; i < count; i++)
                    {
                        long e = buf.ToInt64() + start + (long)i * entry;
                        Marshal.Copy(new IntPtr(e), tb, 0, 4);
                        string tag = Encoding.ASCII.GetString(tb).Replace('\0', ' ');
                        long pa = (uint)Marshal.ReadInt32(new IntPtr(e + 4)), pf = (uint)Marshal.ReadInt32(new IntPtr(e + 8));
                        long pu = x64 ? Marshal.ReadInt64(new IntPtr(e + 16)) : (uint)Marshal.ReadInt32(new IntPtr(e + 12));
                        long na = (uint)Marshal.ReadInt32(new IntPtr(e + (x64 ? 24 : 16))), nf = (uint)Marshal.ReadInt32(new IntPtr(e + (x64 ? 28 : 20)));
                        long nu = x64 ? Marshal.ReadInt64(new IntPtr(e + 32)) : (uint)Marshal.ReadInt32(new IntPtr(e + 24));
                        d[tag + "#" + i] = new PoolTag { Tag = tag, PagedMB = pu / 1048576.0, NonPagedMB = nu / 1048576.0, PagedAllocsOutstanding = pa - pf, NonPagedAllocsOutstanding = na - nf };
                    }
                    // merge duplicates (same tag can appear more than once)
                    return d.Values.GroupBy(t => t.Tag).ToDictionary(g => g.Key, g => new PoolTag
                    {
                        Tag = g.Key, PagedMB = g.Sum(x => x.PagedMB), NonPagedMB = g.Sum(x => x.NonPagedMB),
                        PagedAllocsOutstanding = g.Sum(x => x.PagedAllocsOutstanding), NonPagedAllocsOutstanding = g.Sum(x => x.NonPagedAllocsOutstanding),
                    });
                }
                finally { Marshal.FreeHGlobal(buf); }
            }
            throw new InvalidOperationException("pool tag table did not fit");
        }

        public override void Collect(Engine e)
        {
            var snap = new PoolSnapshot { Time = DateTime.Now };
            Dictionary<string, PoolTag> tags;
            try { tags = Read(); }
            catch (Exception ex) { snap.Error = ex.Message; e.State.Pools = snap; return; }

            var now = DateTime.UtcNow;
            if ((now - _lastBaseline).TotalMinutes >= 10)
            {
                _lastBaseline = now;
                _baselines.Enqueue((now, tags.ToDictionary(k => k.Key, k => (k.Value.PagedMB, k.Value.NonPagedMB))));
                while (_baselines.Count > 7) _baselines.Dequeue();
            }
            var baseline = _baselines.Count > 0 ? _baselines.Peek() : default;
            if (baseline.v != null)
                foreach (var t in tags.Values)
                    if (baseline.v.TryGetValue(t.Tag, out var b)) { t.PagedDeltaMB = t.PagedMB - b.p; t.NonPagedDeltaMB = t.NonPagedMB - b.np; }

            snap.TopPaged = tags.Values.OrderByDescending(t => t.PagedMB).Take(15).ToList();
            snap.TopNonPaged = tags.Values.OrderByDescending(t => t.NonPagedMB).Take(15).ToList();
            snap.TopGrowth = tags.Values.Where(t => t.PagedDeltaMB + t.NonPagedDeltaMB > 1).OrderByDescending(t => t.PagedDeltaMB + t.NonPagedDeltaMB).Take(10).ToList();
            e.State.Pools = snap;

            var big = snap.TopGrowth.FirstOrDefault(t => t.PagedDeltaMB + t.NonPagedDeltaMB > 200);
            double minutes = baseline.v != null ? (now - baseline.t).TotalMinutes : 0;
            e.Alerts.Check("pool-growth", big != null, AlertSeverity.Warning, "Kernel pool",
                () => $"Pool tag '{big.Tag}' grew {big.PagedDeltaMB + big.NonPagedDeltaMB:0} MB in {minutes:0} min (paged {big.PagedMB:0} MB, nonpaged {big.NonPagedMB:0} MB)");

            Rec r(PoolTag t) => new Rec { { "tag", t.Tag }, { "pagedMB", t.PagedMB }, { "nonPagedMB", t.NonPagedMB }, { "pagedDeltaMB", t.PagedDeltaMB }, { "nonPagedDeltaMB", t.NonPagedDeltaMB } };
            e.Store.Write("pooltags", new Rec { { "baselineMinutes", minutes }, { "topPaged", snap.TopPaged.Select(r).ToList() },
                { "topNonPaged", snap.TopNonPaged.Select(r).ToList() }, { "topGrowth", snap.TopGrowth.Select(r).ToList() } });
        }
    }
}
