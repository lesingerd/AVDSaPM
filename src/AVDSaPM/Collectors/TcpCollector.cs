using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using AVDSaPM.Core;
using Microsoft.Win32;

namespace AVDSaPM.Collectors
{
    public sealed class TcpSnapshot
    {
        public DateTime Time;
        public int Total, Established, TimeWait, CloseWait, Listen, Ephemeral, EphemeralCapacity = 16384, EphemeralStart = 49152;
        public List<(string name, int pid, int count, int closeWait)> TopProcesses = new List<(string, int, int, int)>();
    }

    /// <summary>TCP connection table (IPv4 + IPv6) with owning PIDs - catches ephemeral port and CLOSE_WAIT leaks.</summary>
    public sealed class TcpCollector : Collector
    {
        public override string Name => "tcp";
        public override int IntervalSeconds(Config c) => 30;
        public override int TimeoutSeconds => 30;
        private int _start = 49152, _count = 16384;

        public override void Init(Engine e)
        {
            try
            {
                // Honour a customised dynamic port range if set (netsh int ipv4 set dynamicport).
                using (var k = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\Tcpip\Parameters"))
                {
                    var max = k?.GetValue("MaxUserPort");
                    if (max is int m && m > 5000) { _start = 1025; _count = m - 1024; }
                }
            }
            catch { }
        }

        public override void Collect(Engine e)
        {
            var rows = new List<(int state, int localPort, int pid)>();
            Read(Native.AF_INET, 24, 0, 8, 20, rows);
            Read(Native.AF_INET6, 56, 48, 20, 52, rows);
            var s = new TcpSnapshot { Time = DateTime.Now, EphemeralStart = _start, EphemeralCapacity = _count };
            s.Total = rows.Count;
            s.Established = rows.Count(r => r.state == 5);
            s.TimeWait = rows.Count(r => r.state == 11);
            s.CloseWait = rows.Count(r => r.state == 8);
            s.Listen = rows.Count(r => r.state == 2);
            s.Ephemeral = rows.Where(r => r.state != 2 && r.localPort >= _start && r.localPort < _start + _count).Select(r => r.localPort).Distinct().Count();
            var names = e.State.Processes?.All.GroupBy(p => p.Pid).ToDictionary(g => g.Key, g => g.First().Name) ?? new Dictionary<int, string>();
            s.TopProcesses = rows.Where(r => r.state != 2).GroupBy(r => r.pid)
                .Select(g => (g.Key == 0 ? "(no owner / TIME_WAIT)" : names.TryGetValue(g.Key, out var n) ? n : "pid " + g.Key, g.Key, g.Count(), g.Count(r => r.state == 8)))
                .OrderByDescending(x => x.Item3).Take(10).ToList();
            e.State.Tcp = s;
            e.History.Add("tcpEphemeral", DateTime.UtcNow, s.Ephemeral);
            e.History.Add("tcpTotal", DateTime.UtcNow, s.Total);
            e.Alerts.Threshold("tcp-ports", s.Ephemeral * 100.0 / s.EphemeralCapacity, 60, 85, "Network",
                () => $"Ephemeral TCP ports {s.Ephemeral}/{s.EphemeralCapacity} in use; top: {string.Join(", ", s.TopProcesses.Take(3).Select(p => p.name + " " + p.count))}");
            var cw = s.TopProcesses.FirstOrDefault(p => p.closeWait > 500);
            e.Alerts.Check("tcp-closewait", cw.count > 0, AlertSeverity.Warning, "Network", () => $"{cw.name} (pid {cw.pid}) holds {cw.closeWait} CLOSE_WAIT sockets (socket leak)");

            if (!e.OwnsSystemData && e.Role == Role.Agent) return;
            e.Store.Write("tcp", new Rec
            {
                { "total", s.Total }, { "established", s.Established }, { "timeWait", s.TimeWait }, { "closeWait", s.CloseWait }, { "listen", s.Listen },
                { "ephemeral", s.Ephemeral }, { "ephemeralCapacity", s.EphemeralCapacity },
                { "top", s.TopProcesses.Select(p => new Rec { { "name", p.name }, { "pid", p.pid }, { "count", p.count }, { "closeWait", p.closeWait } }).ToList() },
            });
        }

        // rowSize, and byte offsets of dwState, dwLocalPort, dwOwningPid within each row
        private static void Read(int af, int rowSize, int stateOff, int portOff, int pidOff, List<(int, int, int)> rows)
        {
            int size = 0;
            Native.GetExtendedTcpTable(IntPtr.Zero, ref size, false, af, Native.TCP_TABLE_OWNER_PID_ALL, 0);
            for (int attempt = 0; attempt < 4 && size > 0; attempt++)
            {
                size += 16 * 1024;
                IntPtr buf = Marshal.AllocHGlobal(size);
                try
                {
                    uint r = Native.GetExtendedTcpTable(buf, ref size, false, af, Native.TCP_TABLE_OWNER_PID_ALL, 0);
                    if (r == 122) continue; // ERROR_INSUFFICIENT_BUFFER - table grew
                    if (r != 0) return;
                    int n = Marshal.ReadInt32(buf);
                    for (int i = 0; i < n; i++)
                    {
                        long row = buf.ToInt64() + 4 + (long)i * rowSize;
                        int state = Marshal.ReadInt32(new IntPtr(row + stateOff));
                        int portRaw = Marshal.ReadInt32(new IntPtr(row + portOff));
                        int port = ((portRaw & 0xFF) << 8) | ((portRaw >> 8) & 0xFF);
                        int pid = Marshal.ReadInt32(new IntPtr(row + pidOff));
                        rows.Add((state, port, pid));
                    }
                    return;
                }
                finally { Marshal.FreeHGlobal(buf); }
            }
        }
    }
}
