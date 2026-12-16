using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using AVDSaPM.Core;
using Microsoft.Win32;

namespace AVDSaPM.Collectors
{
    public sealed class SvcInfo
    {
        public string Name, Display, State, StartType; public int Pid; public uint Type, ExitCode; public bool Relevant;
        public bool IsDriver => (Type & 0x0B) != 0 && (Type & 0x30) == 0;
    }

    public sealed class ServiceSnapshot
    {
        public DateTime Time;
        public List<SvcInfo> All = new List<SvcInfo>();
        public Dictionary<int, string> ByPid = new Dictionary<int, string>();
        public IEnumerable<SvcInfo> Relevant => All.Where(s => s.Relevant);
        public SvcInfo Find(string name) => All.FirstOrDefault(s => s.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>All services and drivers via EnumServicesStatusEx (no WMI). Flags AVD/FSLogix/logon-relevant ones.</summary>
    public sealed class ServicesCollector : Collector
    {
        public override string Name => "services";
        public override int IntervalSeconds(Config c) => c.GetInt("SlowSeconds", 10, 3600);
        public override int TimeoutSeconds => 30;

        public static readonly Regex RelevantRx = new Regex(
            @"^(frx\w*|fslogix\w*|RDAgent\w*|RdAgent|RDInfra\w*|RDMonitoring\w*|Geneva\w*|WindowsAzureGuestAgent|WindowsAzureTelemetryService|TermService|SessionEnv|UmRdpService|" +
            @"AppReadiness|gpsvc|ProfSvc|Winmgmt|TrustedInstaller|wuauserv|BITS|Themes|AudioSrv|Audiosrv|CryptSvc|Dnscache|LanmanWorkstation|NlaSvc|Netlogon|" +
            @"WinDefend|Sense|MDCoreSvc|SysMain|TabletInputService|TextInputManagementService|ShellHWDetection|UserManager|CoreMessagingRegistrar|" +
            @"WSearch|AppXSvc|StateRepository|MsRdcWebRTCSvc|RemoteDesktop\w*|rdpvideominiport|rdpbus|RDPDR|TSUsbHub|termdd|storvsc|vhdmp|mrxsmb\w*|rdyboost|" +
            @"Microsoft\.RDInfra\w*|AVD\w*|WVD\w*|mocguestagent|himds|GCArcService|ExtensionService|AzureEdgeAgent|vmic\w+)$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private readonly Dictionary<string, (string state, DateTime since)> _pending = new Dictionary<string, (string, DateTime)>();
        private string _lastSig = "";

        private static readonly string[] States = { "", "Stopped", "StartPending", "StopPending", "Running", "ContinuePending", "PausePending", "Paused" };

        public static List<SvcInfo> Enumerate()
        {
            var list = new List<SvcInfo>();
            IntPtr scm = Native.OpenSCManager(null, null, Native.SC_MANAGER_ENUMERATE_SERVICE | Native.SC_MANAGER_CONNECT);
            if (scm == IntPtr.Zero) return list;
            try
            {
                int resume = 0;
                Native.EnumServicesStatusEx(scm, 0, 0x3B, 3, IntPtr.Zero, 0, out int need, out _, ref resume, null);
                int size = need + 8192;
                IntPtr buf = Marshal.AllocHGlobal(size);
                try
                {
                    resume = 0;
                    if (!Native.EnumServicesStatusEx(scm, 0, 0x3B, 3, buf, size, out need, out int n, ref resume, null)) return list;
                    int es = Marshal.SizeOf(typeof(Native.ENUM_SERVICE_STATUS_PROCESS));
                    for (int i = 0; i < n; i++)
                    {
                        var s = (Native.ENUM_SERVICE_STATUS_PROCESS)Marshal.PtrToStructure(new IntPtr(buf.ToInt64() + (long)i * es), typeof(Native.ENUM_SERVICE_STATUS_PROCESS));
                        var info = new SvcInfo
                        {
                            Name = Marshal.PtrToStringUni(s.lpServiceName), Display = Marshal.PtrToStringUni(s.lpDisplayName),
                            State = s.dwCurrentState < States.Length ? States[s.dwCurrentState] : s.dwCurrentState.ToString(),
                            Pid = (int)s.dwProcessId, Type = s.dwServiceType, ExitCode = s.dwWin32ExitCode,
                        };
                        info.Relevant = RelevantRx.IsMatch(info.Name) || (info.Display ?? "").IndexOf("Remote Desktop", StringComparison.OrdinalIgnoreCase) >= 0
                                        || (info.Display ?? "").IndexOf("FSLogix", StringComparison.OrdinalIgnoreCase) >= 0;
                        list.Add(info);
                    }
                }
                finally { Marshal.FreeHGlobal(buf); }
            }
            finally { Native.CloseServiceHandle(scm); }
            foreach (var s in list.Where(x => x.Relevant)) s.StartType = StartType(s.Name);
            return list;
        }

        private static string StartType(string name)
        {
            try
            {
                using (var k = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\" + name))
                {
                    if (k == null) return "";
                    int st = k.GetValue("Start") is int v ? v : -1;
                    bool delayed = k.GetValue("DelayedAutostart") is int d && d == 1;
                    switch (st)
                    {
                        case 0: return "Boot"; case 1: return "System"; case 2: return delayed ? "Auto (delayed)" : "Auto";
                        case 3: return "Manual"; case 4: return "Disabled"; default: return "";
                    }
                }
            }
            catch { return ""; }
        }

        public override void Collect(Engine e)
        {
            var snap = new ServiceSnapshot { Time = DateTime.Now, All = Enumerate() };
            snap.ByPid = snap.All.Where(s => s.Pid > 0).GroupBy(s => s.Pid).ToDictionary(g => g.Key, g => string.Join(",", g.Select(s => s.Name)));
            e.State.Services = snap;

            void mustRun(string name, AlertSeverity sev, string cat)
            {
                var s = snap.Find(name);
                e.Alerts.Check("svc:" + name, s != null && s.State != "Running" && s.StartType != "Disabled" && s.StartType != "Manual", sev, cat,
                    () => $"Service {name} is {s.State} (start: {s.StartType}, exit code {s.ExitCode})");
            }
            mustRun("frxsvc", AlertSeverity.Critical, "FSLogix");
            mustRun("TermService", AlertSeverity.Critical, "RDP");
            mustRun("RDAgentBootLoader", AlertSeverity.Warning, "AVD agent");
            mustRun("ProfSvc", AlertSeverity.Critical, "Logon");

            var now = DateTime.UtcNow;
            foreach (var s in snap.Relevant)
            {
                if (s.State.EndsWith("Pending"))
                {
                    if (!_pending.TryGetValue(s.Name, out var p) || p.state != s.State) _pending[s.Name] = (s.State, now);
                    else if ((now - p.since).TotalMinutes >= 2)
                        e.Alerts.Raise("svc-pending:" + s.Name, AlertSeverity.Warning, "Services", $"Service {s.Name} stuck in {s.State} for {(now - p.since).TotalMinutes:0} min");
                }
                else if (_pending.Remove(s.Name)) e.Alerts.Clear("svc-pending:" + s.Name);
            }

            if (!e.OwnsSystemData && e.Role == Role.Agent) return;
            var rel = snap.Relevant.OrderBy(s => s.Name).ToList();
            var sig = string.Join("|", rel.Select(s => s.Name + s.State + s.Pid));
            if (sig != _lastSig)
            {
                _lastSig = sig;
                e.Store.Write("services", new Rec { { "relevant", rel.Select(s => new Rec { { "name", s.Name }, { "display", s.Display }, { "state", s.State },
                    { "start", s.StartType }, { "pid", s.Pid }, { "exit", s.ExitCode }, { "driver", s.IsDriver } }).ToList() } });
            }
        }
    }
}
