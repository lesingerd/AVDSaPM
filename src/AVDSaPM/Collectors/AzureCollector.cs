using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using AVDSaPM.Core;

namespace AVDSaPM.Collectors
{
    public sealed class ScheduledEvent { public string Id, Type, Status, NotBefore, Description, Source; public int DurationSec; public List<string> Resources = new List<string>(); }

    public sealed class AzureSnapshot
    {
        public DateTime Time;
        public bool IsAzure;
        /// <summary>Platform is known not to be an Azure VM (e.g. Azure Local): IMDS / Scheduled Events cannot exist, so their absence is not an error.</summary>
        public bool NotApplicable;
        public string Source = "", Error = "";
        public List<KeyValuePair<string, string>> Instance = new List<KeyValuePair<string, string>>();
        public List<ScheduledEvent> Events = new List<ScheduledEvent>();
        public DateTime? EventsCheckedAt;
    }

    /// <summary>
    /// Azure Instance Metadata Service (link-local 169.254.169.254, no credentials, no internet):
    /// VM size, region, image, host pool tags, and Scheduled Events (Freeze / Reboot / Redeploy /
    /// Preempt) which explain short "VM froze" incidents.
    /// </summary>
    public sealed class AzureCollector : Collector
    {
        public override string Name => "azure";
        public override int IntervalSeconds(Config c) => 60;
        public override int TimeoutSeconds => 30;
        public override int InitialDelaySeconds => 5;
        public override bool AppliesTo(Engine e) => e.Config.GetBool("ImdsEnabled");

        private DateTime _lastInstance = DateTime.MinValue;
        private AzureSnapshot _snap = new AzureSnapshot();
        private string _lastEventsSig = "";

        private static string Get(string url, int timeoutMs)
        {
            var req = (HttpWebRequest)WebRequest.Create(url);
            req.Proxy = null;                    // IMDS must never go through a proxy
            req.Headers.Add("Metadata", "true");
            req.Timeout = timeoutMs; req.ReadWriteTimeout = timeoutMs;
            using (var resp = (HttpWebResponse)req.GetResponse())
            using (var sr = new StreamReader(resp.GetResponseStream()))
                return sr.ReadToEnd();
        }

        public override void Collect(Engine e)
        {
            var now = DateTime.UtcNow;
            var plat = e.State.Platform;
            if (plat == null && e.Role != Role.Snapshot) return;   // platform detection runs first; decide on the next pass
            bool skipImds = plat != null && plat.NotAzure && !plat.ImdsReachable;
            bool needInstance = (now - _lastInstance).TotalMinutes >= (_snap.IsAzure || skipImds ? 60 : 10);
            if (needInstance)
            {
                _lastInstance = now;
                var s = new AzureSnapshot { Time = DateTime.Now };
                if (skipImds)
                {
                    s.NotApplicable = true;
                    s.Error = $"Not applicable on this platform ({plat.LabelWithConfidence}): Azure IMDS and Scheduled Events exist only on Azure VMs.";
                    if (plat.HimdsReachable) ReadArc(e, s);
                    _snap = s;
                }
                else try
                {
                    var json = Get("http://169.254.169.254/metadata/instance?api-version=2021-02-01", 3000);
                    var o = Json.Parse(json);
                    s.IsAzure = o != null; s.Source = "Azure IMDS (169.254.169.254)";
                    void add(string label, params string[] path) { var v = Json.PathStr(o, path); if (!string.IsNullOrEmpty(v)) s.Instance.Add(new KeyValuePair<string, string>(label, v)); }
                    add("VM name", "compute", "name"); add("VM size", "compute", "vmSize"); add("Location", "compute", "location"); add("Zone", "compute", "zone");
                    add("Resource group", "compute", "resourceGroupName"); add("Subscription", "compute", "subscriptionId"); add("VM id", "compute", "vmId");
                    add("OS type", "compute", "osType"); add("Image publisher", "compute", "storageProfile", "imageReference", "publisher");
                    add("Image offer", "compute", "storageProfile", "imageReference", "offer"); add("Image SKU", "compute", "storageProfile", "imageReference", "sku");
                    add("Image version", "compute", "storageProfile", "imageReference", "version"); add("Image id", "compute", "storageProfile", "imageReference", "id");
                    add("OS disk", "compute", "storageProfile", "osDisk", "managedDisk", "storageAccountType"); add("OS disk caching", "compute", "storageProfile", "osDisk", "caching");
                    add("Ephemeral OS disk", "compute", "storageProfile", "osDisk", "diffDiskSettings", "option");
                    add("Priority", "compute", "priority"); add("Eviction policy", "compute", "evictionPolicy"); add("Placement group", "compute", "placementGroupId");
                    add("License type", "compute", "licenseType"); add("Security type", "compute", "securityProfile", "securityType");
                    if (Json.Path(o, "compute", "tagsList") is object[] tags)
                        foreach (var t in tags.OfType<IDictionary<string, object>>())
                            s.Instance.Add(new KeyValuePair<string, string>("Tag " + Convert.ToString(t["name"]), Convert.ToString(t["value"])));
                    if (Json.Path(o, "network", "interface") is object[] nics)
                        foreach (var n in nics)
                            if (Json.Path(n, "ipv4", "ipAddress") is object[] ips)
                                foreach (var ip in ips) s.Instance.Add(new KeyValuePair<string, string>("Private IP", Json.PathStr(ip, "privateIpAddress")));
                    foreach (var kv in s.Instance.Where(k => k.Key == "VM name" || k.Key == "Resource group" || k.Key.StartsWith("Tag ")))
                        foreach (var part in kv.Value.Split('/')) if (part.Length > 3 && !part.Equals("providers", StringComparison.OrdinalIgnoreCase) && !part.StartsWith("Microsoft.")) Redactor.AddToken(part, "azure");
                    if (e.OwnsSystemData || e.Role != Role.Agent)
                        e.Store.Write("azure", new Rec { { "kind", "instance" }, { "values", s.Instance.Select(k => new Rec { { "name", k.Key }, { "value", k.Value } }).ToList() } });
                }
                catch (Exception ex)
                {
                    s.IsAzure = false;
                    s.Error = "Azure IMDS not reachable" + (plat?.IsAzure == true ? " although this is an Azure VM (guest firewall / route / proxy?)" : " (not an Azure VM?)") + ": " + ex.Message;
                    if (plat?.HimdsReachable == true) ReadArc(e, s);
                }
                if (!skipImds) { s.Events = _snap.Events; _snap = s; }
            }

            if (_snap.IsAzure)
            {
                try
                {
                    var json = Get("http://169.254.169.254/metadata/scheduledevents?api-version=2020-07-01", 5000);
                    var o = Json.Parse(json);
                    var list = new List<ScheduledEvent>();
                    if (Json.Path(o, "Events") is object[] evs)
                        foreach (var ev in evs)
                        {
                            var se = new ScheduledEvent
                            {
                                Id = Json.PathStr(ev, "EventId"), Type = Json.PathStr(ev, "EventType"), Status = Json.PathStr(ev, "EventStatus"),
                                NotBefore = Json.PathStr(ev, "NotBefore"), Description = Json.PathStr(ev, "Description"), Source = Json.PathStr(ev, "EventSource"),
                            };
                            int.TryParse(Json.PathStr(ev, "DurationInSeconds"), out se.DurationSec);
                            if (Json.Path(ev, "Resources") is object[] res) se.Resources = res.Select(Convert.ToString).ToList();
                            list.Add(se);
                        }
                    _snap.Events = list; _snap.EventsCheckedAt = DateTime.Now;
                    var sig = string.Join("|", list.Select(x => x.Id + x.Status));
                    if (sig != _lastEventsSig)
                    {
                        _lastEventsSig = sig;
                        e.Store.Write("azure", new Rec { { "kind", "scheduledEvents" }, { "events", list.Select(x => new Rec { { "id", x.Id }, { "type", x.Type },
                            { "status", x.Status }, { "notBefore", x.NotBefore }, { "durationSec", x.DurationSec }, { "source", x.Source }, { "description", x.Description } }).ToList() } });
                    }
                    e.Alerts.Check("azure-scheduled", list.Count > 0, list.Any(x => x.Type == "Reboot" || x.Type == "Redeploy" || x.Type == "Preempt" || x.Type == "Terminate") ? AlertSeverity.Critical : AlertSeverity.Warning,
                        "Azure", () => "Azure scheduled event(s): " + string.Join("; ", list.Select(x => $"{x.Type} {x.Status} not before {x.NotBefore} ({x.DurationSec}s) {x.Description}")));
                }
                catch (Exception ex) { Log.Debug("azure", "scheduled events: " + ex.Message); }
            }
            _snap.Time = DateTime.Now;
            e.State.Azure = _snap;
        }

        /// <summary>
        /// Azure Arc Hybrid Instance Metadata Service (Connected Machine agent, localhost:40342): the
        /// Arc equivalent of IMDS on Azure Local / Arc-enabled machines. Instance metadata needs no token.
        /// </summary>
        private static void ReadArc(Engine e, AzureSnapshot s)
        {
            try
            {
                var o = Json.Parse(Get(PlatformCollector.HimdsUrl + "/metadata/instance?api-version=2020-06-01", 3000));
                s.Source = "Azure Arc HIMDS (localhost:40342)";
                void add(string label, params string[] path) { var v = Json.PathStr(o, path); if (!string.IsNullOrEmpty(v)) s.Instance.Add(new KeyValuePair<string, string>(label, v)); }
                add("Arc machine name", "compute", "name"); add("Arc resource id", "compute", "resourceId"); add("Location", "compute", "location");
                add("Resource group", "compute", "resourceGroupName"); add("Subscription", "compute", "subscriptionId"); add("VM id", "compute", "vmId");
                add("Azure environment", "compute", "azEnvironment"); add("OS type", "compute", "osType"); add("OS SKU", "compute", "sku"); add("OS version", "compute", "version");
                if (Json.Path(o, "compute", "tagsList") is object[] tags)
                    foreach (var t in tags.OfType<IDictionary<string, object>>())
                        s.Instance.Add(new KeyValuePair<string, string>("Tag " + Convert.ToString(t["name"]), Convert.ToString(t["value"])));
                foreach (var kv in s.Instance.Where(k => k.Key == "Arc machine name" || k.Key == "Resource group" || k.Key.StartsWith("Tag ")))
                    Redactor.AddToken(kv.Value, "azure");
                if (e.OwnsSystemData || e.Role != Role.Agent)
                    e.Store.Write("azure", new Rec { { "kind", "arc-instance" }, { "values", s.Instance.Select(k => new Rec { { "name", k.Key }, { "value", k.Value } }).ToList() } });
            }
            catch (Exception ex) { s.Instance.Add(new KeyValuePair<string, string>("Arc HIMDS", "not readable: " + ex.Message)); }
        }
    }
}
