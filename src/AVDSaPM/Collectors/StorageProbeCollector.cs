using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using AVDSaPM.Core;

namespace AVDSaPM.Collectors
{
    public sealed class ProbeResult
    {
        public StorageTarget Target;
        public double DnsMs = double.NaN, ConnectMs = double.NaN, DirMs = double.NaN;
        public bool Ok, DirOk; public string Error = "", Address = "";
        public string Summary => Ok
            ? $"TCP {Target.Port} {ConnectMs:0} ms (DNS {DnsMs:0} ms)" + (double.IsNaN(DirMs) ? "" : $", path {(DirOk ? "accessible" : "not accessible to " + Environment.UserName)} {DirMs:0} ms")
            : "FAILED: " + Error;
    }

    public sealed class StorageProbeSnapshot { public DateTime Time; public List<ProbeResult> Results = new List<ProbeResult>(); }

    /// <summary>
    /// Reachability and latency of FSLogix storage (VHDLocations / Cloud Cache) and the AVDSaPM
    /// share: DNS, TCP connect (445/443) and a path existence check, each with a hard timeout.
    /// </summary>
    public sealed class StorageProbeCollector : Collector
    {
        public override string Name => "storage-probe";
        public override int IntervalSeconds(Config c) => c.GetInt("SlowSeconds", 10, 3600);
        public override int TimeoutSeconds => 60;
        public override int InitialDelaySeconds => 10;
        private static int _hungDirProbes;

        public override void Collect(Engine e)
        {
            var targets = FslogixCollector.Targets(e).GroupBy(x => x.Source + "|" + x.Raw).Select(g => g.First()).Take(16).ToList();
            if (e.Config.GetBool("AvdProbes")) targets.AddRange(AvdTargets().Take(8));
            var snap = new StorageProbeSnapshot { Time = DateTime.Now };
            foreach (var t in targets)
                snap.Results.Add(Probe(t));
            e.State.StorageProbes = snap;

            bool onPrem = e.State.Platform?.NotAzure == true;
            foreach (var r in snap.Results)
            {
                string key = "probe:" + r.Target.Source + ":" + r.Target.Host;
                bool isShare = r.Target.Source == "AVDSaPM share";
                if (r.Target.IsAvd)
                    e.Alerts.Check(key, !r.Ok, AlertSeverity.Warning, "AVD connectivity",
                        () => $"{r.Target.Source} {r.Target.Host}: {r.Error}" + (onPrem ? " (on-premises network path: check proxy / firewall / DNS)" : ""));
                else
                    e.Alerts.Check(key, !r.Ok, isShare ? AlertSeverity.Warning : AlertSeverity.Critical, isShare ? "Data share" : "FSLogix storage",
                        () => $"{r.Target.Source} {r.Target.Host}: {r.Error}");
            }
            var worst = snap.Results.Where(r => r.Ok && !r.Target.IsAvd).Select(r => r.ConnectMs).DefaultIfEmpty(double.NaN).Max();
            e.History.Add("storageConnectMs", DateTime.UtcNow, worst);

            if (snap.Results.Count > 0 && (e.OwnsSystemData || e.Role != Role.Agent))
                e.Store.Write("storage-probe", new Rec { { "results", snap.Results.Select(r => new Rec {
                    { "source", r.Target.Source }, { "kind", r.Target.Kind }, { "host", r.Target.Host }, { "port", r.Target.Port }, { "ok", r.Ok }, { "dnsMs", r.DnsMs },
                    { "connectMs", r.ConnectMs }, { "dirMs", r.DirMs }, { "dirOk", r.DirOk }, { "error", r.Error } }).ToList() } });
        }

        /// <summary>
        /// AVD control-plane endpoints exactly as the AVD agent uses them (URIs stored under
        /// HKLM\SOFTWARE\Microsoft\RDInfraAgent, e.g. broker / diagnostics), plus Entra ID sign-in.
        /// Nothing is probed when the AVD agent is not installed.
        /// </summary>
        public static List<StorageTarget> AvdTargets()
        {
            var list = new List<StorageTarget>();
            foreach (var r in Reg.Dump(@"SOFTWARE\Microsoft\RDInfraAgent", 0))
            {
                var m = System.Text.RegularExpressions.Regex.Match(r.Value ?? "", @"^\s*https?://([A-Za-z0-9.\-]+)(?::(\d+))?", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                if (!m.Success) continue;
                int port = m.Groups[2].Success ? int.Parse(m.Groups[2].Value) : (r.Value.TrimStart().StartsWith("http:", StringComparison.OrdinalIgnoreCase) ? 80 : 443);
                list.Add(new StorageTarget { Source = "AVD " + r.Name, Raw = m.Value.Trim(), Host = m.Groups[1].Value, Port = port, Kind = "avd" });
            }
            if (list.Count > 0 || Reg.Get(@"SOFTWARE\Microsoft\RDInfraAgent", "IsRegistered") != null)
                list.Add(new StorageTarget { Source = "Entra ID sign-in", Raw = "login.microsoftonline.com", Host = "login.microsoftonline.com", Port = 443, Kind = "avd" });
            return list.GroupBy(t => t.Host.ToLowerInvariant() + ":" + t.Port).Select(g => g.First()).ToList();
        }

        public static ProbeResult Probe(StorageTarget t)
        {
            var r = new ProbeResult { Target = t };
            if (string.IsNullOrEmpty(t.Host)) { r.Error = "no host in " + t.Raw; return r; }
            var sw = Stopwatch.StartNew();
            IPAddress[] addrs;
            try
            {
                var task = Dns.GetHostAddressesAsync(t.Host);
                if (!task.Wait(5000)) { r.Error = "DNS timeout"; return r; }
                addrs = task.Result;
                r.DnsMs = sw.Elapsed.TotalMilliseconds;
            }
            catch (Exception ex) { r.Error = "DNS: " + (ex.InnerException ?? ex).Message; return r; }
            var ip = addrs.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork) ?? addrs.FirstOrDefault();
            if (ip == null) { r.Error = "DNS returned no address"; return r; }
            r.Address = ip.ToString();
            try
            {
                using (var c = new TcpClient(ip.AddressFamily))
                {
                    sw.Restart();
                    var ar = c.BeginConnect(ip, t.Port, null, null);
                    if (!ar.AsyncWaitHandle.WaitOne(5000)) { r.Error = $"TCP {t.Port} connect timeout"; return r; }
                    c.EndConnect(ar);
                    r.ConnectMs = sw.Elapsed.TotalMilliseconds;
                    r.Ok = true;
                }
            }
            catch (Exception ex) { r.Error = $"TCP {t.Port}: " + ex.Message; return r; }

            if (!string.IsNullOrEmpty(t.Path) && _hungDirProbes < 4)
            {
                bool ok = false;
                var path = t.Path.Replace("%username%", "").Replace("%USERNAME%", "");
                var th = new Thread(() => { try { ok = Directory.Exists(path); } catch { } }) { IsBackground = true, Name = "dir-probe" };
                sw.Restart();
                th.Start();
                if (th.Join(8000)) { r.DirMs = sw.Elapsed.TotalMilliseconds; r.DirOk = ok; }
                else { Interlocked.Increment(ref _hungDirProbes); r.Error = "path check hung > 8 s"; r.Ok = false; ThreadPool.QueueUserWorkItem(_ => { th.Join(); Interlocked.Decrement(ref _hungDirProbes); }); }
            }
            return r;
        }
    }
}
