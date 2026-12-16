using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using AVDSaPM.Core;
using Microsoft.Win32;

namespace AVDSaPM.Collectors
{
    public sealed class SoftwareItem { public string Name, Version, Publisher, InstallDate; }

    public sealed class AvdSnapshot
    {
        public DateTime Time;
        public List<RegItem> Agent = new List<RegItem>();
        public List<RegItem> Rds = new List<RegItem>();
        public List<RegItem> Limits = new List<RegItem>();
        public List<SoftwareItem> Software = new List<SoftwareItem>();
        public string OsCaption = "", OsBuild = "", EditionId = "";
        public bool? IsRegistered;
        public string AgentVersion = "";
        public List<string> SxsStacks = new List<string>();
    }

    /// <summary>
    /// AVD agent / boot loader / monitoring agent registry state (tokens never read), RDS policy and
    /// listener configuration, OS build, resource limits that matter for leaks, and AVD-relevant
    /// installed software.
    /// </summary>
    public sealed class AvdCollector : Collector
    {
        public override string Name => "avd";
        public override int IntervalSeconds(Config c) => 600;
        public override int TimeoutSeconds => 60;
        public override int InitialDelaySeconds => 2;

        private static readonly Regex SoftwareRx = new Regex(
            @"FSLogix|Remote Desktop|RDInfra|RD Agent|RDAgent|SxS|Geneva|Teams|WebRTC|Multimedia Redirection|MMR|OneDrive|Microsoft 365|Office|Azure|" +
            @"Defender|Sense|Edge|Windows App|Citrix|VMware|Horizon|Nerdio|Liquidware|ControlUp|Sepago|Lakeside|Ivanti|AppSense|App-V|MSIX|Zoom|Webex|Chrome|Firefox|CrowdStrike|SentinelOne|Trend Micro|Sophos|Symantec|McAfee|Trellix|Carbon Black",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        public override void Collect(Engine e)
        {
            var s = new AvdSnapshot { Time = DateTime.Now };
            s.Agent.AddRange(Reg.Dump(@"SOFTWARE\Microsoft\RDInfraAgent", 2));
            s.Agent.AddRange(Reg.Dump(@"SOFTWARE\Microsoft\RDAgentBootLoader", 1));
            s.Agent.AddRange(Reg.Dump(@"SOFTWARE\Microsoft\RDMonitoringAgent", 1));
            s.Agent.AddRange(Reg.Dump(@"SOFTWARE\Microsoft\Teams", 0));
            var reg = Reg.Get(@"SOFTWARE\Microsoft\RDInfraAgent", "IsRegistered");
            if (reg is int ir) s.IsRegistered = ir == 1;
            s.AgentVersion = s.Agent.FirstOrDefault(r => r.Name.IndexOf("AgentVersion", StringComparison.OrdinalIgnoreCase) >= 0)?.Value ?? "";

            s.Rds.AddRange(Reg.Dump(@"SOFTWARE\Policies\Microsoft\Windows NT\Terminal Services", 0));
            s.Rds.AddRange(Reg.Dump(@"SYSTEM\CurrentControlSet\Control\Terminal Server", 0));
            s.Rds.AddRange(Reg.Dump(@"SYSTEM\CurrentControlSet\Control\Terminal Server\WinStations", 1,
                subkeyFilter: n => n.StartsWith("rdp-sxs", StringComparison.OrdinalIgnoreCase) || n.Equals("RDP-Tcp", StringComparison.OrdinalIgnoreCase))
                .Where(r => r.Path.EndsWith("WinStations") || Regex.IsMatch(r.Name, "^(fEnable|fDisable|MaxConnectionTime|MaxDisconnectionTime|MaxIdleTime|SecurityLayer|UserAuthentication|fInheritMax|PortNumber|LoadableProtocol_Object|WFProfilePath|fReconnectSame|fResetBroken|SelectNetworkDetect|SelectTransport|ColorDepth|MaxMonitors|MaxXResolution|MaxYResolution|WdName|PdName)", RegexOptions.IgnoreCase)));
            s.SxsStacks = s.Rds.Where(r => r.Path.IndexOf("rdp-sxs", StringComparison.OrdinalIgnoreCase) >= 0).Select(r => r.Path.Substring(r.Path.LastIndexOf('\\') + 1)).Distinct().ToList();

            // Limits relevant to "degrades until unresponsive"
            s.Limits.AddRange(Reg.Dump(@"SYSTEM\CurrentControlSet\Control\Session Manager\SubSystems", 0).Where(r => r.Name == "Windows"));
            s.Limits.AddRange(Reg.Dump(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Windows", 0).Where(r => r.Name.EndsWith("ProcessHandleQuota")));
            s.Limits.AddRange(Reg.Dump(@"SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management", 0)
                .Where(r => Regex.IsMatch(r.Name, "PagingFiles|ExistingPageFiles|PagedPoolSize|NonPagedPoolSize|ClearPageFileAtShutdown|DisablePagingExecutive")));
            s.Limits.AddRange(Reg.Dump(@"SYSTEM\CurrentControlSet\Services\Tcpip\Parameters", 0).Where(r => Regex.IsMatch(r.Name, "MaxUserPort|TcpTimedWaitDelay")));
            s.Limits.AddRange(Reg.Dump(@"SYSTEM\CurrentControlSet\Control\Session Manager", 0).Where(r => r.Name == "HeapDeCommitFreeBlockThreshold"));

            s.OsCaption = Reg.Get(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion", "ProductName") as string ?? "";
            s.EditionId = Reg.Get(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion", "EditionID") as string ?? "";
            var dv = Reg.Get(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion", "DisplayVersion") as string ?? "";
            var build = Reg.Get(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion", "CurrentBuild") as string ?? "";
            var ubr = Reg.Get(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion", "UBR");
            s.OsBuild = $"{dv} {build}.{ubr}".Trim();
            s.Software = Software();
            e.State.Avd = s;

            e.Alerts.Check("avd-unregistered", s.IsRegistered == false, AlertSeverity.Warning, "AVD agent", () => "RDInfraAgent IsRegistered=0 (host not registered to a host pool)");

            if (!e.OwnsSystemData && e.Role == Role.Agent) return;
            e.Store.Write("avd", new Rec
            {
                { "os", s.OsCaption }, { "edition", s.EditionId }, { "build", s.OsBuild }, { "isRegistered", s.IsRegistered }, { "sxs", s.SxsStacks },
                { "agent", s.Agent.Select(r => r.ToRec()).ToList() }, { "rds", s.Rds.Select(r => r.ToRec()).ToList() },
                { "limits", s.Limits.Select(r => r.ToRec()).ToList() },
                { "software", s.Software.Select(x => new Rec { { "name", x.Name }, { "version", x.Version }, { "publisher", x.Publisher }, { "installed", x.InstallDate } }).ToList() },
            });
        }

        public static List<SoftwareItem> Software()
        {
            var list = new List<SoftwareItem>();
            foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
            {
                try
                {
                    using (var hk = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view))
                    using (var k = hk.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall"))
                    {
                        if (k == null) continue;
                        foreach (var sub in k.GetSubKeyNames())
                        {
                            using (var sk = k.OpenSubKey(sub))
                            {
                                var name = sk?.GetValue("DisplayName") as string;
                                if (string.IsNullOrEmpty(name) || !SoftwareRx.IsMatch(name)) continue;
                                if (sk.GetValue("SystemComponent") is int sc && sc == 1 && name.IndexOf("FSLogix", StringComparison.OrdinalIgnoreCase) < 0 && name.IndexOf("Remote Desktop", StringComparison.OrdinalIgnoreCase) < 0) continue;
                                list.Add(new SoftwareItem { Name = name, Version = sk.GetValue("DisplayVersion") as string ?? "", Publisher = sk.GetValue("Publisher") as string ?? "", InstallDate = sk.GetValue("InstallDate") as string ?? "" });
                            }
                        }
                    }
                }
                catch { }
            }
            return list.GroupBy(x => x.Name + x.Version).Select(g => g.First()).OrderBy(x => x.Name).ToList();
        }
    }
}
