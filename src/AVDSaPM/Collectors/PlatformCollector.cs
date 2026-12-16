using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.ServiceProcess;
using System.Text;
using System.Text.RegularExpressions;
using AVDSaPM.Core;

namespace AVDSaPM.Collectors
{
    public enum PlatformKind { Unknown, AzureVm, AzureLocal, HyperVOnPrem, OtherVirtual, Physical }

    public sealed class PlatformInfo
    {
        public DateTime Time;
        public PlatformKind Kind;
        public string Confidence = "";          // confirmed | likely | configured | unknown
        public string Hypervisor = "", Manufacturer = "", Product = "", BiosVersion = "", AssetTag = "";
        public bool AzureAssetTag, MultiSession, AvdAgent;
        public string PhysicalHost = "", PhysicalHostFqdn = "", HyperVVmName = "", HyperVVmId = "";
        public bool ImdsReachable, WireServerReachable, HimdsReachable;
        public string AzureGuestAgent = "", MocGuestAgent = "", ArcAgent = "";   // service state, "" = not installed
        public List<KeyValuePair<string, string>> Arc = new List<KeyValuePair<string, string>>();
        public List<string> Evidence = new List<string>();
        public List<string> Notes = new List<string>();

        public bool IsAzure => Kind == PlatformKind.AzureVm;
        public bool IsAzureLocal => Kind == PlatformKind.AzureLocal;
        /// <summary>Known not to be an Azure VM: Azure IMDS / Scheduled Events / WireServer are expected to be absent.</summary>
        public bool NotAzure => Kind != PlatformKind.AzureVm && Kind != PlatformKind.Unknown;

        public string Label
        {
            get
            {
                switch (Kind)
                {
                    case PlatformKind.AzureVm: return "Azure VM";
                    case PlatformKind.AzureLocal: return "Azure Local VM";
                    case PlatformKind.HyperVOnPrem: return "Hyper-V VM (on-premises)";
                    case PlatformKind.OtherVirtual: return (Hypervisor.Length > 0 ? Hypervisor : "Other") + " VM";
                    case PlatformKind.Physical: return "Physical machine";
                    default: return "Unknown platform";
                }
            }
        }
        public string LabelWithConfidence => Label + (Confidence.Length > 0 && Confidence != "confirmed" ? " (" + Confidence + ")" : "");
    }

    /// <summary>
    /// Works out where this VM runs - Azure, Azure Local (formerly Azure Stack HCI, on-premises
    /// Hyper-V managed through Azure Arc), another hypervisor or bare metal - so that Azure-only
    /// signals (IMDS, Scheduled Events, WireServer) are not reported as failures where they cannot
    /// exist, and on-premises specifics (physical Hyper-V node, Arc agent, live migration) are shown.
    /// Everything is local: SMBIOS, registry, service states and link-local TCP connects.
    /// </summary>
    public sealed class PlatformCollector : Collector
    {
        public override string Name => "platform";
        public override int IntervalSeconds(Config c) => 120;
        public override int TimeoutSeconds => 30;
        public override int InitialDelaySeconds => 0;

        /// <summary>SMBIOS chassis asset tag that every Azure (public cloud) VM carries.</summary>
        public const string AzureAssetTagValue = "7783-7084-3265-9085-8269-3286-77";
        public const string HimdsUrl = "http://localhost:40342";

        private string _lastSig = "";
        private string _lastHost = "";

        public override void Collect(Engine e)
        {
            var p = Detect(e.Config.Get("Platform"));
            e.State.Platform = p;

            foreach (var t in new[] { p.PhysicalHost, p.PhysicalHostFqdn, p.HyperVVmName }) Redactor.AddToken(t, "node");
            foreach (var kv in p.Arc.Where(k => k.Key == "resourceName" || k.Key == "resourceGroup")) Redactor.AddToken(kv.Value, "azure");

            // The physical Hyper-V host changing under a running VM = live migration (Azure Local: drain,
            // cluster-aware updating, load balancing; Azure: service healing). Short freezes follow it.
            if (_lastHost.Length > 0 && p.PhysicalHost.Length > 0 && !p.PhysicalHost.Equals(_lastHost, StringComparison.OrdinalIgnoreCase))
            {
                e.Alerts.Raise("host-moved", AlertSeverity.Warning, "Platform", $"VM moved to another physical host ({_lastHost} -> {p.PhysicalHost}) - live migration; short freezes and RDP reconnects are expected around this time");
                e.Store.Write("platform", new Rec { { "kind", "host-change" }, { "from", _lastHost }, { "to", p.PhysicalHost } });
            }
            if (p.PhysicalHost.Length > 0) _lastHost = p.PhysicalHost;

            if (p.IsAzureLocal)
            {
                e.Alerts.Check("arc-agent", p.ArcAgent.Length > 0 && p.ArcAgent != "Running", AlertSeverity.Warning, "Azure Local",
                    () => $"Azure Connected Machine agent (himds) is {p.ArcAgent} - Arc VM management, extensions and Arc metadata unavailable");
                e.Alerts.Check("moc-agent", p.MocGuestAgent.Length > 0 && p.MocGuestAgent != "Running", AlertSeverity.Warning, "Azure Local",
                    () => $"Azure Local VM guest agent (mocguestagent) is {p.MocGuestAgent}");
            }

            var sig = string.Join("|", p.Kind, p.Confidence, p.PhysicalHost, p.ImdsReachable, p.WireServerReachable, p.HimdsReachable, p.AzureGuestAgent, p.MocGuestAgent, p.ArcAgent);
            if (sig != _lastSig)
            {
                if (_lastSig.Length > 0) Log.Info("platform", "platform state changed: " + p.LabelWithConfidence);
                else Log.Info("platform", "platform: " + p.LabelWithConfidence + (p.PhysicalHost.Length > 0 ? ", physical host " + p.PhysicalHost : ""));
                _lastSig = sig;
                if (e.OwnsSystemData || e.Role != Role.Agent)
                    e.Store.Write("platform", ToRec(p));
            }
        }

        public static Rec ToRec(PlatformInfo p) => new Rec
        {
            { "kind", "detected" }, { "platform", p.Kind.ToString() }, { "label", p.Label }, { "confidence", p.Confidence },
            { "hypervisor", p.Hypervisor }, { "manufacturer", p.Manufacturer }, { "product", p.Product }, { "bios", p.BiosVersion },
            { "azureAssetTag", p.AzureAssetTag }, { "physicalHost", p.PhysicalHost }, { "physicalHostFqdn", p.PhysicalHostFqdn },
            { "hypervVmName", p.HyperVVmName }, { "hypervVmId", p.HyperVVmId },
            { "imds", p.ImdsReachable }, { "wireServer", p.WireServerReachable }, { "himds", p.HimdsReachable },
            { "azureGuestAgent", p.AzureGuestAgent }, { "mocGuestAgent", p.MocGuestAgent }, { "arcAgent", p.ArcAgent },
            { "multiSession", p.MultiSession }, { "avdAgent", p.AvdAgent },
            { "arc", p.Arc.Select(k => new Rec { { "name", k.Key }, { "value", k.Value } }).ToList() },
            { "evidence", p.Evidence }, { "notes", p.Notes },
        };

        public static PlatformInfo Detect(string overrideValue = "auto")
        {
            var p = new PlatformInfo { Time = DateTime.Now };

            // ---- firmware / SMBIOS
            const string bios = @"HARDWARE\DESCRIPTION\System\BIOS";
            p.Manufacturer = (Reg.Get(bios, "SystemManufacturer") as string ?? "").Trim();
            p.Product = (Reg.Get(bios, "SystemProductName") as string ?? "").Trim();
            p.BiosVersion = (Reg.Get(bios, "BIOSVersion") as string ?? "").Trim();
            var smb = ReadSmbios();
            if (smb.manufacturer.Length > 0 && p.Manufacturer.Length == 0) p.Manufacturer = smb.manufacturer;
            if (smb.product.Length > 0 && p.Product.Length == 0) p.Product = smb.product;
            p.AssetTag = smb.assetTag;
            p.AzureAssetTag = p.AssetTag == AzureAssetTagValue;
            p.Hypervisor = HypervisorFrom(p.Manufacturer + " " + p.Product + " " + p.BiosVersion);

            // ---- Hyper-V data exchange (KVP) written by the host: present on Hyper-V, Azure and Azure Local
            const string kvp = @"SOFTWARE\Microsoft\Virtual Machine\Guest\Parameters";
            p.PhysicalHost = Reg.Get(kvp, "PhysicalHostName") as string ?? "";
            p.PhysicalHostFqdn = Reg.Get(kvp, "PhysicalHostNameFullyQualified") as string ?? "";
            p.HyperVVmName = Reg.Get(kvp, "VirtualMachineName") as string ?? "";
            p.HyperVVmId = Reg.Get(kvp, "VirtualMachineId") as string ?? "";
            if (p.Hypervisor.Length == 0 && (p.PhysicalHost.Length > 0 || p.HyperVVmId.Length > 0)) p.Hypervisor = "Hyper-V";

            // ---- agents
            p.AzureGuestAgent = SvcState("WindowsAzureGuestAgent");
            p.MocGuestAgent = SvcState("mocguestagent");
            p.ArcAgent = SvcState("himds");
            p.MultiSession = string.Equals(Reg.Get(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion", "EditionID") as string, "ServerRdsh", StringComparison.OrdinalIgnoreCase);
            p.AvdAgent = Reg.Get(@"SOFTWARE\Microsoft\RDInfraAgent", "IsRegistered") != null || SvcState("RDAgentBootLoader").Length > 0;
            ReadArcConfig(p);

            // ---- link-local endpoints (TCP connect only, short timeouts, never through a proxy)
            p.ImdsReachable = TcpOpen("169.254.169.254", 80, 1000);
            p.WireServerReachable = TcpOpen("168.63.129.16", 80, 1000);
            p.HimdsReachable = p.ArcAgent.Length > 0 && TcpOpen("127.0.0.1", 40342, 1000);

            Classify(p, overrideValue);
            return p;
        }

        private static void Classify(PlatformInfo p, string overrideValue)
        {
            var ev = p.Evidence;
            if (p.AzureAssetTag) ev.Add("SMBIOS chassis asset tag is the Azure tag");
            else if (p.AssetTag.Length > 0) ev.Add("SMBIOS chassis asset tag is not the Azure tag");
            if (p.Hypervisor.Length > 0) ev.Add($"Hypervisor: {p.Hypervisor} ({p.Manufacturer} / {p.Product})");
            else if (p.Manufacturer.Length > 0) ev.Add($"No hypervisor signature in firmware ({p.Manufacturer} / {p.Product})");
            ev.Add("Azure IMDS 169.254.169.254:80 " + (p.ImdsReachable ? "reachable" : "not reachable"));
            ev.Add("Azure WireServer 168.63.129.16:80 " + (p.WireServerReachable ? "reachable" : "not reachable"));
            if (p.AzureGuestAgent.Length > 0) ev.Add("Azure VM agent (WindowsAzureGuestAgent): " + p.AzureGuestAgent);
            if (p.MocGuestAgent.Length > 0) ev.Add("Azure Local VM guest agent (mocguestagent): " + p.MocGuestAgent);
            if (p.ArcAgent.Length > 0) ev.Add("Azure Arc Connected Machine agent (himds): " + p.ArcAgent + (p.HimdsReachable ? ", HIMDS localhost:40342 reachable" : ""));
            var arcRes = p.Arc.FirstOrDefault(k => k.Key.Equals("resourceId", StringComparison.OrdinalIgnoreCase)).Value ?? "";
            if (arcRes.Length > 0) ev.Add("Arc resource type: " + Regex.Match(arcRes, @"providers/([^/]+/[^/]+)", RegexOptions.IgnoreCase).Groups[1].Value);
            if (p.PhysicalHost.Length > 0) ev.Add("Hyper-V physical host: " + p.PhysicalHost);
            if (p.MultiSession) ev.Add("Windows Enterprise multi-session (licensed only on Azure and Azure Local)");
            if (p.AvdAgent) ev.Add("AVD agent installed");

            bool hyperV = p.Hypervisor == "Hyper-V";
            bool azure = p.AzureAssetTag || p.ImdsReachable || p.WireServerReachable || p.AzureGuestAgent.Length > 0;

            switch ((overrideValue ?? "auto").Trim().ToLowerInvariant())
            {
                case "azure": p.Kind = PlatformKind.AzureVm; p.Confidence = "configured"; break;
                case "azurelocal": case "hci": case "azurestackhci": p.Kind = PlatformKind.AzureLocal; p.Confidence = "configured"; break;
                case "onprem": case "hyperv": p.Kind = hyperV ? PlatformKind.HyperVOnPrem : PlatformKind.OtherVirtual; p.Confidence = "configured"; break;
                default:
                    if (azure) { p.Kind = PlatformKind.AzureVm; p.Confidence = p.AzureAssetTag || p.ImdsReachable ? "confirmed" : "likely"; }
                    else if (hyperV && p.MocGuestAgent.Length > 0) { p.Kind = PlatformKind.AzureLocal; p.Confidence = "confirmed"; }
                    else if (hyperV && (p.ArcAgent.Length > 0 || p.MultiSession || p.AvdAgent)) { p.Kind = PlatformKind.AzureLocal; p.Confidence = "likely"; }
                    else if (hyperV) { p.Kind = PlatformKind.HyperVOnPrem; p.Confidence = "likely"; }
                    else if (p.Hypervisor.Length > 0) { p.Kind = PlatformKind.OtherVirtual; p.Confidence = "likely"; }
                    else if (p.Manufacturer.Length > 0) { p.Kind = PlatformKind.Physical; p.Confidence = "likely"; }
                    else { p.Kind = PlatformKind.Unknown; p.Confidence = "unknown"; }
                    break;
            }

            var n = p.Notes;
            switch (p.Kind)
            {
                case PlatformKind.AzureVm:
                    if (!p.ImdsReachable) n.Add("Azure VM but IMDS 169.254.169.254 is not reachable: check guest firewall / routes / proxy settings; Scheduled Events will be missed.");
                    break;
                case PlatformKind.AzureLocal:
                    n.Add("Azure IMDS, Scheduled Events and WireServer do not exist on Azure Local - their absence is expected, not a fault.");
                    n.Add("Host maintenance shows up as live migration (physical host change) or cluster-aware updating, not as Azure Scheduled Events.");
                    n.Add("Connectivity to the AVD control plane, Entra ID and any Azure Files storage crosses the on-premises network / proxy / firewall - see the AVD service probes.");
                    if (p.PhysicalHost.Length > 0) n.Add("Compare incidents across VMs on the same physical node (" + p.PhysicalHost + ") to spot noisy neighbours or node-level storage issues.");
                    if (p.ArcAgent.Length == 0) n.Add("Azure Arc agent (himds) not installed: Arc metadata not available.");
                    break;
                case PlatformKind.HyperVOnPrem:
                case PlatformKind.OtherVirtual:
                case PlatformKind.Physical:
                    n.Add("Not an Azure VM: Azure IMDS / Scheduled Events are not expected.");
                    break;
            }
        }

        private static string HypervisorFrom(string s)
        {
            if (Regex.IsMatch(s, @"Microsoft Corporation.*Virtual Machine|Hyper-V|VRTUAL", RegexOptions.IgnoreCase)) return "Hyper-V";
            if (s.IndexOf("VMware", StringComparison.OrdinalIgnoreCase) >= 0) return "VMware";
            if (Regex.IsMatch(s, @"Nutanix|AHV", RegexOptions.IgnoreCase)) return "Nutanix AHV";
            if (Regex.IsMatch(s, @"QEMU|KVM|Red Hat|oVirt|Proxmox", RegexOptions.IgnoreCase)) return "KVM";
            if (Regex.IsMatch(s, @"Xen|Amazon EC2", RegexOptions.IgnoreCase)) return "Xen / EC2";
            if (Regex.IsMatch(s, @"VirtualBox|innotek", RegexOptions.IgnoreCase)) return "VirtualBox";
            if (Regex.IsMatch(s, @"Google Compute", RegexOptions.IgnoreCase)) return "Google Compute Engine";
            if (Regex.IsMatch(s, @"Parallels", RegexOptions.IgnoreCase)) return "Parallels";
            return "";
        }

        private static string SvcState(string name)
        {
            try { using (var sc = new ServiceController(name)) return sc.Status.ToString(); }
            catch { return ""; }
        }

        private static bool TcpOpen(string host, int port, int timeoutMs)
        {
            try
            {
                using (var c = new TcpClient(AddressFamily.InterNetwork))
                {
                    var ar = c.BeginConnect(IPAddress.Parse(host), port, null, null);
                    if (!ar.AsyncWaitHandle.WaitOne(timeoutMs)) return false;
                    c.EndConnect(ar);
                    return true;
                }
            }
            catch { return false; }
        }

        /// <summary>Arc agent configuration (no secrets in this file; names filtered anyway).</summary>
        private static void ReadArcConfig(PlatformInfo p)
        {
            try
            {
                var f = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "AzureConnectedMachineAgent", "Config", "agentconfig.json");
                if (!File.Exists(f)) return;
                if (!(Json.Parse(File.ReadAllText(f)) is IDictionary<string, object> o)) return;
                foreach (var kv in o)
                {
                    if (!Regex.IsMatch(kv.Key, @"^(resource|subscription|tenant|location|cloud|vmId|vmUuid|privateLinkScope|correlation)", RegexOptions.IgnoreCase)) continue;
                    if (Redactor.IsSecretName(kv.Key) || kv.Value == null || kv.Value is IDictionary<string, object> || kv.Value is object[]) continue;
                    var v = Convert.ToString(kv.Value);
                    if (v.Length > 0 && v.Length < 400) p.Arc.Add(new KeyValuePair<string, string>(kv.Key, v));
                }
            }
            catch (Exception ex) { Log.Debug("platform", "arc config: " + ex.Message); }
        }

        /// <summary>Type 1 (system) manufacturer / product and type 3 (chassis) asset tag from raw SMBIOS.</summary>
        private static (string manufacturer, string product, string assetTag) ReadSmbios()
        {
            try
            {
                const uint RSMB = 0x52534D42;
                uint size = Native.GetSystemFirmwareTable(RSMB, 0, null, 0);
                if (size == 0 || size > 1 << 20) return ("", "", "");
                var buf = new byte[size];
                if (Native.GetSystemFirmwareTable(RSMB, 0, buf, size) == 0) return ("", "", "");
                int len = BitConverter.ToInt32(buf, 4), pos = 8, end = Math.Min(buf.Length, 8 + len);
                string man = "", prod = "", tag = "";
                while (pos + 4 <= end)
                {
                    byte type = buf[pos], hlen = buf[pos + 1];
                    if (hlen < 4 || pos + hlen > end) break;
                    // strings follow the formatted area, each NUL-terminated, set ends with a double NUL
                    var strings = new List<string>();
                    int s = pos + hlen, start = s;
                    while (s + 1 < end && !(buf[s] == 0 && buf[s + 1] == 0))
                    {
                        if (buf[s] == 0) { strings.Add(Encoding.ASCII.GetString(buf, start, s - start)); start = s + 1; }
                        s++;
                    }
                    if (s > start) strings.Add(Encoding.ASCII.GetString(buf, start, s - start));
                    string str(int off) { if (off >= hlen) return ""; int i = buf[pos + off]; return i >= 1 && i <= strings.Count ? strings[i - 1].Trim() : ""; }
                    if (type == 1) { man = str(4); prod = str(5); }
                    if (type == 3 && tag.Length == 0) tag = str(8);
                    if (type == 127) break;
                    pos = s + 2;
                }
                return (man, prod, tag);
            }
            catch { return ("", "", ""); }
        }
    }
}
