using System;
using System.Collections.Generic;

namespace AVDSaPM.Core
{
    /// <summary>Fixed-capacity time series (thread-safe). Oldest points are overwritten.</summary>
    public sealed class Series
    {
        private readonly DateTime[] _t;
        private readonly double[] _v;
        private int _start, _count;
        private readonly object _gate = new object();
        public string Name { get; }
        public Series(string name, int capacity) { Name = name; _t = new DateTime[capacity]; _v = new double[capacity]; }

        public void Add(DateTime t, double v)
        {
            lock (_gate)
            {
                int idx = (_start + _count) % _v.Length;
                _t[idx] = t; _v[idx] = v;
                if (_count < _v.Length) _count++; else _start = (_start + 1) % _v.Length;
            }
        }

        public int Count { get { lock (_gate) return _count; } }

        public (DateTime[] t, double[] v) Snapshot(TimeSpan? window = null)
        {
            lock (_gate)
            {
                var cut = window.HasValue ? DateTime.UtcNow - window.Value : DateTime.MinValue;
                var lt = new List<DateTime>(_count); var lv = new List<double>(_count);
                for (int i = 0; i < _count; i++)
                {
                    int idx = (_start + i) % _v.Length;
                    if (_t[idx] < cut) continue;
                    lt.Add(_t[idx]); lv.Add(_v[idx]);
                }
                return (lt.ToArray(), lv.ToArray());
            }
        }

        public double Last { get { lock (_gate) return _count == 0 ? double.NaN : _v[(_start + _count - 1) % _v.Length]; } }
    }

    /// <summary>Named collection of series for the UI and trend analysis.</summary>
    public sealed class History
    {
        private readonly Dictionary<string, Series> _s = new Dictionary<string, Series>(StringComparer.OrdinalIgnoreCase);
        private readonly int _cap;
        public History(int capacity) { _cap = capacity; }

        public Series Get(string name)
        {
            lock (_s)
            {
                if (!_s.TryGetValue(name, out var s)) { s = new Series(name, _cap); _s[name] = s; }
                return s;
            }
        }

        public bool TryGet(string name, out Series s) { lock (_s) return _s.TryGetValue(name, out s); }
        public void Add(string name, DateTime t, double v) { if (!double.IsNaN(v)) Get(name).Add(t, v); }
    }

    public static class Stats
    {
        /// <summary>Least-squares fit. Returns slope per hour and R². x in hours.</summary>
        public static (double slopePerHour, double r2, double hours) Trend(DateTime[] t, double[] v)
        {
            int n = v.Length;
            if (n < 3) return (0, 0, 0);
            double t0 = t[0].Ticks;
            double sx = 0, sy = 0, sxx = 0, sxy = 0, syy = 0;
            for (int i = 0; i < n; i++)
            {
                double x = (t[i].Ticks - t0) / (double)TimeSpan.TicksPerHour, y = v[i];
                sx += x; sy += y; sxx += x * x; sxy += x * y; syy += y * y;
            }
            double den = n * sxx - sx * sx;
            if (Math.Abs(den) < 1e-12) return (0, 0, 0);
            double slope = (n * sxy - sx * sy) / den;
            double rden = Math.Sqrt(den * (n * syy - sy * sy));
            double r = rden < 1e-12 ? 0 : (n * sxy - sx * sy) / rden;
            double hours = (t[n - 1].Ticks - t0) / (double)TimeSpan.TicksPerHour;
            return (slope, r * r, hours);
        }
    }
}
