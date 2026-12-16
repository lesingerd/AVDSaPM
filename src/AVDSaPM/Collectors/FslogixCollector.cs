using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using AVDSaPM.Core;
using Microsoft.Win32;

namespace AVDSaPM.Collectors
{
    public sealed class FslSession { public string Sid, User, Kind; public List<RegItem> Values = new List<RegItem>(); }
    public sealed class Check { public string Name, Status, Detail; } // Status: OK | WARN | FAIL | INFO

    public sealed class StorageTarget { public string Source, Raw, Host, Path; public int Port; public string Kind = "storage"; /* storage | avd */ public bool IsAvd => Kind == "avd"; }

    public sealed class FslogixSnapshot
    {
        public DateTime Time;
        public bool Installed;
        public string Version = "", InstallPath = "";
        public List<RegItem> Config = new List<RegItem>();
        public List<FslSession> Sessions = new List<FslSession>();
        public List<string> RecentProblems = new List<string>();   // ERROR / WARN log lines
        public List<FslLogGroup> LogGroups = new List<FslLogGroup>(); // the same lines grouped by message, with assessment
        public List<string> Tail = new List<string>();             // last lines of all logs
        public List<Check> Checks = new List<Check>();
        public List<StorageTarget> Targets = new List<StorageTarget>();
        public int ErrorsLastHour;
    }

    /// <summary>FSLogix install, effective configuration, per-session state, log errors and health checks.</summary>
    public sealed class FslogixCollector : Collector
    {
        public override string Name => "fslogix";
        public override int IntervalSeconds(Config c) => c.GetInt("SlowSeconds", 10, 3600);
        public override int TimeoutSeconds => 60;

        private const string P = @"SOFTWARE\FSLogix\Profiles", PP = @"SOFTWARE\Policies\FSLogix\Profiles";
        private const string O = @"SOFTWARE\FSLogix\ODFC", OP = @"SOFTWARE\Policies\FSLogix\ODFC";
        private static readonly Regex Problem = new Regex(@"\[(ERROR|WARN)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private readonly Dictionary<string, long> _offsets = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        private readonly LinkedList<string> _problems = new LinkedList<string>();
        private readonly LinkedList<(DateTime t, string line)> _problemTimes = new LinkedList<(DateTime, string)>();
        private readonly LinkedList<string> _tail = new LinkedList<string>();
        private readonly FslogixLogGroups _groups = new FslogixLogGroups();
        private string _lastConfigSig = "", _lastSessionSig = "";
        private DateTime _lastConfigWrite = DateTime.MinValue;

        public override void Collect(Engine e)
        {
            var s = new FslogixSnapshot { Time = DateTime.Now };
            var svc = e.State.Services;
            s.InstallPath = Reg.Get(@"SOFTWARE\FSLogix\Apps", "InstallPath") as string ?? "";
            var exe = Path.Combine(s.InstallPath.Length > 0 ? s.InstallPath : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "FSLogix", "Apps"), "frxsvc.exe");
            if (File.Exists(exe)) { try { s.Version = FileVersionInfo.GetVersionInfo(exe).FileVersion ?? ""; } catch { } }
            s.Installed = File.Exists(exe) || svc?.Find("frxsvc") != null;

            foreach (var path in new[] { P, PP, O, OP, @"SOFTWARE\FSLogix\Apps", @"SOFTWARE\FSLogix\Logging", @"SOFTWARE\Policies\FSLogix\Logging", @"SOFTWARE\FSLogix\CloudCache" })
                s.Config.AddRange(Reg.Dump(path, 0));

            s.Sessions.AddRange(ReadSessions(P + @"\Sessions", "Profile"));
            s.Sessions.AddRange(ReadSessions(O + @"\Sessions", "ODFC"));
            s.Targets = Targets(e);
            ReadLogs(e);
            lock (_problems) { s.RecentProblems = _problems.ToList(); s.Tail = _tail.ToList(); }
            s.LogGroups = _groups.Snapshot();
            var hourAgo = DateTime.Now.AddHours(-1);
            lock (_problems) s.ErrorsLastHour = _problemTimes.Count(x => x.t >= hourAgo && x.line.IndexOf("ERROR", StringComparison.OrdinalIgnoreCase) >= 0);
            s.Checks = Checks(e, s);
            e.State.Fslogix = s;

            if (s.Installed)
            {
                var lastErr = s.RecentProblems.LastOrDefault(l => l.IndexOf("ERROR", StringComparison.OrdinalIgnoreCase) >= 0);
                e.Alerts.Check("fsl-errors", s.ErrorsLastHour > 0, s.ErrorsLastHour >= 10 ? AlertSeverity.Critical : AlertSeverity.Warning, "FSLogix",
                    () => $"{s.ErrorsLastHour} FSLogix log error(s) in the last hour. Last: {Trim(lastErr, 160)}");
                // Recognised messages that matter, seen while running in the last hour (lines from before start are history, not alerts).
                var recent = s.LogGroups.Where(g => g.CountSinceStart > 0 && g.Assessment >= FslAssessment.Notable && g.Last.HasValue && g.Last >= hourAgo).ToList();
                foreach (var lvl in new[] { FslAssessment.Critical, FslAssessment.Notable })
                {
                    var hit = recent.Where(g => g.Assessment == lvl).OrderByDescending(g => g.Last).FirstOrDefault();
                    e.Alerts.Check("fsl-known-" + lvl.ToString().ToLowerInvariant(), hit != null, lvl == FslAssessment.Critical ? AlertSeverity.Critical : AlertSeverity.Warning, "FSLogix",
                        () => $"FSLogix {hit.Area}: {Trim(hit.Example, 140)} (x{hit.CountSinceStart}) - {Trim(hit.Hint, 160)}");
                }
            }

            if (!e.OwnsSystemData && e.Role == Role.Agent) return;
            var cfgSig = string.Join("|", s.Config.Select(c => c.Path + c.Name + c.Value)) + s.Version;
            if (cfgSig != _lastConfigSig || (DateTime.UtcNow - _lastConfigWrite).TotalMinutes >= 60)
            {
                _lastConfigSig = cfgSig; _lastConfigWrite = DateTime.UtcNow;
                e.Store.Write("fslogix", new Rec { { "kind", "config" }, { "installed", s.Installed }, { "version", s.Version },
                    { "config", s.Config.Select(c => c.ToRec()).ToList() },
                    { "checks", s.Checks.Select(c => new Rec { { "check", c.Name }, { "status", c.Status }, { "detail", c.Detail } }).ToList() } });
            }
            var sesSig = string.Join("|", s.Sessions.SelectMany(x => x.Values.Select(v => x.Sid + v.Name + v.Value)));
            if (sesSig != _lastSessionSig)
            {
                _lastSessionSig = sesSig;
                e.Store.Write("fslogix", new Rec { { "kind", "sessions" }, { "sessions", s.Sessions.Select(x => new Rec { { "sid", x.Sid }, { "user", x.User },
                    { "type", x.Kind }, { "values", x.Values.Select(v => new Rec { { "name", v.Name }, { "value", v.Value } }).ToList() } }).ToList() } });
            }
        }

        private static List<FslSession> ReadSessions(string path, string kind)
        {
            var list = new List<FslSession>();
            try
            {
                using (var k = Registry.LocalMachine.OpenSubKey(path))
                {
                    if (k == null) return list;
                    foreach (var sid in k.GetSubKeyNames())
                    {
                        var fs = new FslSession { Sid = sid, Kind = kind, User = SidToName(sid) };
                        fs.Values = Reg.Dump(path + "\\" + sid, 1);
                        list.Add(fs);
                    }
                }
            }
            catch { }
            return list;
        }

        public static string SidToName(string sid)
        {
            try
            {
                var n = new SecurityIdentifier(sid).Translate(typeof(NTAccount)).Value;
                Redactor.AddToken(n.Contains("\\") ? n.Substring(n.IndexOf('\\') + 1) : n, "user");
                return n;
            }
            catch { return ""; }
        }

        private void ReadLogs(Engine e)
        {
            var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "FSLogix", "Logs");
            if (!Directory.Exists(root)) return;
            int written = 0;
            foreach (var dir in Directory.GetDirectories(root))
            {
                FileInfo newest;
                try { newest = new DirectoryInfo(dir).GetFiles("*.log").OrderByDescending(f => f.LastWriteTimeUtc).FirstOrDefault(); }
                catch { continue; }
                if (newest == null) continue;
                string area = Path.GetFileName(dir);
                foreach (var line in ReadNew(newest.FullName, out bool initial))
                {
                    var l = area + " | " + line;
                    FslLogGroup grp = null;
                    lock (_problems)
                    {
                        _tail.AddLast(l); while (_tail.Count > 400) _tail.RemoveFirst();
                        if (Problem.IsMatch(line))
                        {
                            grp = _groups.Add(area, newest.Name, newest.LastWriteTime, line, initial);
                            _problems.AddLast(initial ? "(before start) " + l : l); while (_problems.Count > 300) _problems.RemoveFirst();
                            if (!initial) { _problemTimes.AddLast((DateTime.Now, line)); while (_problemTimes.Count > 2000) _problemTimes.RemoveFirst(); }
                        }
                    }
                    if (!initial && Problem.IsMatch(line) && written++ < 200 && (e.OwnsSystemData || e.Role != Role.Agent))
                        e.Store.Write("fslogix-log", new Rec { { "area", area }, { "file", newest.Name }, { "line", line },
                            { "level", grp?.Level }, { "code", grp?.Code }, { "pattern", grp?.Pattern }, { "assessment", grp?.Assessment.ToString() } });
                }
            }
        }

        private IEnumerable<string> ReadNew(string path, out bool initial)
        {
            var lines = new List<string>();
            initial = !_offsets.ContainsKey(path);
            try
            {
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    long len = fs.Length;
                    if (!_offsets.TryGetValue(path, out long off) || off > len) off = Math.Max(0, len - 64 * 1024); // first look: recent context
                    if (len - off > 2 * 1024 * 1024) off = len - 2 * 1024 * 1024;
                    var bom = new byte[2];
                    fs.Read(bom, 0, 2);
                    bool unicode = bom[0] == 0xFF && bom[1] == 0xFE;
                    if (unicode && off % 2 == 1) off++;
                    if (off < 2 && unicode) off = 2;
                    fs.Seek(off, SeekOrigin.Begin);
                    var buf = new byte[len - off];
                    int read = 0;
                    while (read < buf.Length) { int n = fs.Read(buf, read, buf.Length - read); if (n <= 0) break; read += n; }
                    var text = (unicode ? Encoding.Unicode : Encoding.UTF8).GetString(buf, 0, read);
                    int lastNl = text.LastIndexOf('\n');
                    if (lastNl < 0) { _offsets[path] = off; return lines; }  // wait for a complete line
                    var complete = text.Substring(0, lastNl + 1);
                    _offsets[path] = off + (unicode ? Encoding.Unicode : Encoding.UTF8).GetByteCount(complete);
                    // First look started mid-file: the text before the first newline is the tail of a cut line.
                    if (initial && off > (unicode ? 2 : 0)) { int firstNl = complete.IndexOf('\n'); complete = firstNl >= 0 ? complete.Substring(firstNl + 1) : ""; }
                    foreach (var l in complete.Split('\n')) { var t = l.TrimEnd('\r'); if (t.Trim().Length > 0) lines.Add(Redactor.ScrubSecrets(t)); }
                }
            }
            catch (Exception ex) { Log.Debug("fslogix", "log read " + path + ": " + ex.Message); }
            if (_offsets.Count > 50) foreach (var k in _offsets.Keys.Where(k => !File.Exists(k)).ToList()) _offsets.Remove(k);
            return lines;
        }

        public static List<StorageTarget> Targets(Engine e)
        {
            var list = new List<StorageTarget>();
            foreach (var (src, pol, reg) in new[] { ("Profiles", PP, P), ("ODFC", OP, O) })
            {
                foreach (var loc in Reg.MultiOrList(Reg.Effective(pol, reg, "VHDLocations")))
                    AddUnc(list, src + " VHDLocations", loc);
                var ccd = Reg.Effective(pol, reg, "CCDLocations");
                var raw = ccd is string[] arr ? string.Join(";", arr) : ccd as string;
                foreach (var (type, conn) in ParseCcd(raw))
                {
                    if (type.Equals("smb", StringComparison.OrdinalIgnoreCase)) AddUnc(list, src + " CCD smb", conn);
                    else
                    {
                        string host = "";
                        var m = Regex.Match(conn, @"(?i)BlobEndpoint=https?://([^/;]+)");
                        if (m.Success) host = m.Groups[1].Value;
                        else
                        {
                            var an = Regex.Match(conn, @"(?i)AccountName=([^;]+)"); var sfx = Regex.Match(conn, @"(?i)EndpointSuffix=([^;]+)");
                            if (an.Success) host = an.Groups[1].Value + ".blob." + (sfx.Success ? sfx.Groups[1].Value : "core.windows.net");
                        }
                        list.Add(new StorageTarget { Source = src + " CCD " + type, Raw = Redactor.ScrubSecrets(conn), Host = host, Port = 443 });
                    }
                }
            }
            if (!string.IsNullOrWhiteSpace(e.Config.SharePath)) AddUnc(list, "AVDSaPM share", e.Config.SharePath);
            return list;
        }

        private static void AddUnc(List<StorageTarget> list, string src, string unc)
        {
            unc = unc.Trim().Trim('"');
            var m = Regex.Match(unc, @"^\\\\([^\\]+)\\?");
            list.Add(new StorageTarget { Source = src, Raw = unc, Host = m.Success ? m.Groups[1].Value : "", Path = unc, Port = 445 });
        }

        public static IEnumerable<(string type, string conn)> ParseCcd(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) yield break;
            var idx = Regex.Matches(raw, @"(?i)type\s*=").Cast<Match>().Select(m => m.Index).ToList();
            for (int i = 0; i < idx.Count; i++)
            {
                var entry = raw.Substring(idx[i], (i + 1 < idx.Count ? idx[i + 1] : raw.Length) - idx[i]).Trim().TrimEnd(';');
                var type = Regex.Match(entry, @"(?i)type\s*=\s*([a-z]+)").Groups[1].Value;
                var cs = Regex.Match(entry, @"(?i)connectionString\s*=\s*""?(.*?)""?\s*$");
                yield return (type, cs.Success ? cs.Groups[1].Value : "");
            }
        }

        private static List<Check> Checks(Engine e, FslogixSnapshot s)
        {
            var c = new List<Check>();
            void add(string n, string st, string d) => c.Add(new Check { Name = n, Status = st, Detail = d });
            if (!s.Installed) { add("FSLogix installed", "INFO", "FSLogix Apps not found on this machine"); return c; }
            add("FSLogix installed", "OK", "Version " + s.Version);
            var en = Reg.Effective(PP, P, "Enabled");
            add("Profile container enabled", en is int i && i == 1 ? "OK" : "WARN", en == null ? "Enabled not set" : "Enabled=" + en);
            var vhd = Reg.MultiOrList(Reg.Effective(PP, P, "VHDLocations")).ToList();
            var ccd = Reg.Effective(PP, P, "CCDLocations");
            add("Storage location configured", vhd.Count > 0 || ccd != null ? "OK" : "FAIL",
                vhd.Count > 0 ? "VHDLocations: " + string.Join("; ", vhd) : ccd != null ? "Cloud Cache (CCDLocations)" : "Neither VHDLocations nor CCDLocations is set");
            var svc = e.State.Services;
            foreach (var n in new[] { "frxsvc", "frxdrv", "frxdrvvss" })
            {
                var x = svc?.Find(n);
                add("Service/driver " + n, x == null ? "WARN" : x.State == "Running" ? "OK" : "FAIL", x == null ? "not present" : x.State + " (" + x.StartType + ")");
            }
            if (ccd != null)
            {
                var x = svc?.Find("frxccds");
                add("Cloud Cache service frxccds", x?.State == "Running" ? "OK" : "FAIL", x == null ? "not present" : x.State);
            }
            int lockedCount = Reg.Effective(PP, P, "LockedRetryCount") is int lc ? lc : 12;
            int lockedInt = Reg.Effective(PP, P, "LockedRetryInterval") is int li ? li : 5;
            add("Locked VHD retry window", lockedCount * lockedInt > 90 ? "WARN" : "INFO",
                $"LockedRetryCount={lockedCount} x LockedRetryInterval={lockedInt}s = up to {lockedCount * lockedInt}s of black screen if the VHD is locked by another host");
            int reCount = Reg.Effective(PP, P, "ReAttachRetryCount") is int rc ? rc : 60;
            int reInt = Reg.Effective(PP, P, "ReAttachIntervalSeconds") is int ri ? ri : 10;
            add("Re-attach retry window", "INFO", $"ReAttachRetryCount={reCount} x ReAttachIntervalSeconds={reInt}s");
            foreach (var n in new[] { "PreventLoginWithFailure", "PreventLoginWithTempProfile", "DeleteLocalProfileWhenVHDShouldApply", "ProfileType", "VolumeType",
                "SizeInMBs", "IsDynamic", "FlipFlopProfileDirectoryName", "AccessNetworkAsComputerObject", "ConcurrentUserSessions", "ClearCacheOnLogoff",
                "HealthyProvidersRequiredForRegister", "RoamIdentity", "RoamSearch", "OutlookCachedMode", "KeepLocalDir" })
            {
                var v = Reg.Effective(PP, P, n);
                if (v != null) add("Setting " + n, "INFO", Reg.Format(v, RegistryValueKind.Unknown));
            }
            add("Defender VHD/VHDX exclusions", DefenderVhdExcluded(out string detail), detail);
            add("FSLogix errors (last hour)", s.ErrorsLastHour == 0 ? "OK" : "WARN", s.ErrorsLastHour + " ERROR line(s) in FSLogix logs");
            var probes = e.State.StorageProbes;
            if (probes != null)
                foreach (var p in probes.Results)
                    add("Reach " + p.Target.Source, p.Ok ? (p.ConnectMs > e.Config.GetInt("SmbLatencyWarnMs") ? "WARN" : "OK") : "FAIL", p.Summary);
            return c;
        }

        private static string DefenderVhdExcluded(out string detail)
        {
            var found = new List<string>();
            bool denied = false;
            foreach (var key in new[] { @"SOFTWARE\Microsoft\Windows Defender\Exclusions\Extensions", @"SOFTWARE\Policies\Microsoft\Windows Defender\Exclusions\Extensions",
                                        @"SOFTWARE\Microsoft\Windows Defender\Exclusions\Paths", @"SOFTWARE\Policies\Microsoft\Windows Defender\Exclusions\Paths" })
            {
                try
                {
                    using (var k = Registry.LocalMachine.OpenSubKey(key))
                        if (k != null) found.AddRange(k.GetValueNames().Where(n => n.IndexOf("vhd", StringComparison.OrdinalIgnoreCase) >= 0 || n.IndexOf("frx", StringComparison.OrdinalIgnoreCase) >= 0));
                }
                catch (UnauthorizedAccessException) { denied = true; }
                catch (System.Security.SecurityException) { denied = true; }
            }
            if (found.Count > 0) { detail = "Exclusions: " + string.Join("; ", found.Distinct().Take(8)); return "OK"; }
            detail = denied ? "Cannot read Defender exclusions without admin (run the service)" : "No .vhd/.vhdx exclusion found (FSLogix recommends excluding container files)";
            return denied ? "INFO" : "WARN";
        }

        private static string Trim(string s, int n) => s == null ? "" : s.Length > n ? s.Substring(0, n) + "…" : s;
    }
}
