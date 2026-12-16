using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;

namespace AVDSaPM.Collectors
{
    /// <summary>How much a recognised FSLogix log message matters.</summary>
    public enum FslAssessment { Unknown = 0, Benign = 1, Notable = 2, Critical = 3 }

    /// <summary>One FSLogix log message type (same area, level, code and normalised text) with counts.</summary>
    public sealed class FslLogGroup
    {
        public string Key, Area, Level, Code, Pattern, Example, CodeText = "", Hint = "";
        public FslAssessment Assessment;
        /// <summary>Display order: critical, notable, unrecognised, then known-benign.</summary>
        public int Rank => Assessment == FslAssessment.Critical ? 3 : Assessment == FslAssessment.Notable ? 2 : Assessment == FslAssessment.Unknown ? 1 : 0;
        public int Count, CountSinceStart;
        public DateTime? First, Last;
        public DateTime LastSeenUtc;                     // for eviction
        public List<string> Recent = new List<string>(); // last few raw lines
        public List<(int pid, DateTime? at)> Pids = new List<(int, DateTime?)>();

        public FslLogGroup Clone() => new FslLogGroup
        {
            Key = Key, Area = Area, Level = Level, Code = Code, Pattern = Pattern, Example = Example, CodeText = CodeText, Hint = Hint,
            Assessment = Assessment, Count = Count, CountSinceStart = CountSinceStart, First = First, Last = Last, LastSeenUtc = LastSeenUtc,
            Recent = Recent.ToList(), Pids = Pids.ToList(),
        };
    }

    /// <summary>
    /// Turns raw FSLogix log lines into message groups: parses
    /// <c>[HH:mm:ss.fff][tid:xxxxxxxx.xxxxxxxx][WARN:  00000005]   message</c>, normalises the
    /// variable parts (numbers, pids, SIDs, GUIDs, paths) so repeats collapse into one row with a
    /// count, decodes the Win32 / HRESULT code and attaches a short assessment from a small table
    /// of well-known messages.
    /// </summary>
    public sealed class FslogixLogGroups
    {
        private static readonly Regex LineRx = new Regex(
            @"^\s*\[(?<t>\d{1,2}:\d{2}:\d{2}(?:\.\d{1,3})?)\](?:\[tid:[^\]]*\])?\[(?<lvl>ERROR|WARN(?:ING)?|INFO)\s*:?\s*(?<code>[0-9A-Fa-f]{1,8})?\s*\]\s*(?<msg>.*)$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex PidRx = new Regex(@"\bpid\s*[:=]?\s*(\d{1,7})\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex DateInName = new Regex(@"(20\d{2})(\d{2})(\d{2})", RegexOptions.Compiled);

        private static readonly (Regex rx, Regex area, FslAssessment level, string hint)[] Known =
        {
            (new Regex(@"Failed to OpenProcess and get the process name", RegexOptions.IgnoreCase), null, FslAssessment.Benign,
                "frxsvc could not open a process while evaluating its rules - typically a protected process (antivirus, system) or one that had already exited. Usually harmless; the pids are resolved below where AVDSaPM saw them."),
            (new Regex(@"Failed to get computer'?s group SIDs", RegexOptions.IgnoreCase), null, FslAssessment.Notable,
                "FSLogix could not reach a domain controller to read the computer's group memberships. Harmless at boot before the network is up; near a logon, group-based include / exclude rules can evaluate wrongly (no container, temporary profile, slow or black logon). Check DC and DNS reachability at that time."),
            (new Regex(@"domain either does not exist or could not be contacted|ERROR_NO_SUCH_DOMAIN", RegexOptions.IgnoreCase), null, FslAssessment.Notable,
                "Domain controller not reachable from this host at that moment (DNS, network, DC load)."),
            (new Regex(@"being used by another process|sharing violation|is locked|LockedRetry|already attached", RegexOptions.IgnoreCase), null, FslAssessment.Critical,
                "The profile / ODFC container is in use - usually still attached to another session or host. The logon waits LockedRetryCount x LockedRetryInterval (a black screen) and may then fall back to a local or temporary profile."),
            (new Regex(@"network path was not found|network name cannot be found|network location cannot be reached|semaphore timeout|specified server cannot perform", RegexOptions.IgnoreCase), null, FslAssessment.Critical,
                "Container storage not reachable (name resolution, SMB 445, share name or storage outage). Compare with FSLogix -> Storage reachability and SMB latency at that time."),
            (new Regex(@"not enough space on the disk|disk is full|maximum size", RegexOptions.IgnoreCase), null, FslAssessment.Critical,
                "No space: the share, the container (SizeInMBs reached) or a local disk is full."),
            (new Regex(@"Access is denied", RegexOptions.IgnoreCase), new Regex(@"^(Profile|ODFC)$", RegexOptions.IgnoreCase), FslAssessment.Critical,
                "Access denied on container storage: check share and NTFS permissions for the user (creator / owner) and the computer account."),
            (new Regex(@"corrupt|chkdsk|file system.*(error|repair)|unrecognized (file system|volume)", RegexOptions.IgnoreCase), null, FslAssessment.Critical,
                "Container file system problem: the VHD(x) may need repair or recreation."),
            (new Regex(@"[Rr]eattach", RegexOptions.None), null, FslAssessment.Notable,
                "Container was re-attached after losing its storage connection - transient storage or network problem at that time."),
            (new Regex(@"Cloud ?Cache|CCD|provider.*(unhealthy|offline|failed)", RegexOptions.IgnoreCase), null, FslAssessment.Notable,
                "Cloud Cache provider problem: one storage provider was unavailable or slow; check each provider's reachability."),
            (new Regex(@"timed? ?out|timeout", RegexOptions.IgnoreCase), null, FslAssessment.Notable,
                "An FSLogix operation timed out - often slow storage, slow DC or contention at logon."),
        };

        private readonly Dictionary<string, FslLogGroup> _groups = new Dictionary<string, FslLogGroup>();
        private const int MaxGroups = 400;

        /// <summary>Adds one problem line. <paramref name="beforeStart"/> = already in the log when AVDSaPM started.</summary>
        public FslLogGroup Add(string area, string fileName, DateTime fileDate, string line, bool beforeStart)
        {
            string level = "", code = "", msg = line; DateTime? at = null;
            var m = LineRx.Match(line);
            if (m.Success)
            {
                level = m.Groups["lvl"].Value.ToUpperInvariant().StartsWith("WARN") ? "WARN" : m.Groups["lvl"].Value.ToUpperInvariant();
                code = m.Groups["code"].Value;
                msg = m.Groups["msg"].Value.Trim();
                if (TimeSpan.TryParse(m.Groups["t"].Value, CultureInfo.InvariantCulture, out var tod)) at = DateFrom(fileName, fileDate).Add(tod);
            }
            else level = line.IndexOf("ERROR", StringComparison.OrdinalIgnoreCase) >= 0 ? "ERROR" : "WARN";

            string pattern = Normalize(msg);
            string key = area + "|" + level + "|" + code + "|" + pattern;
            lock (_groups)
            {
                if (!_groups.TryGetValue(key, out var g))
                {
                    if (_groups.Count >= MaxGroups)
                        foreach (var old in _groups.Values.OrderBy(x => x.LastSeenUtc).Take(_groups.Count - MaxGroups + 1).ToList()) _groups.Remove(old.Key);
                    g = new FslLogGroup { Key = key, Area = area, Level = level, Code = code, Pattern = pattern, CodeText = DecodeCode(code) };
                    Assess(g, msg);
                    _groups[key] = g;
                }
                g.Count++;
                if (!beforeStart) g.CountSinceStart++;
                if (at.HasValue) { if (!g.First.HasValue || at < g.First) g.First = at; if (!g.Last.HasValue || at > g.Last) g.Last = at; }
                g.LastSeenUtc = DateTime.UtcNow;
                g.Example = msg;
                g.Recent.Add((beforeStart ? "(before start) " : "") + line); if (g.Recent.Count > 5) g.Recent.RemoveAt(0);
                foreach (Match pm in PidRx.Matches(msg))
                    if (int.TryParse(pm.Groups[1].Value, out int pid)) { g.Pids.Add((pid, at)); if (g.Pids.Count > 50) g.Pids.RemoveAt(0); }
                return g;
            }
        }

        public List<FslLogGroup> Snapshot()
        {
            lock (_groups) return _groups.Values.Select(g => g.Clone()).ToList();
        }

        /// <summary>Message text with the variable parts replaced, so repeats of one message share a key.</summary>
        public static string Normalize(string msg)
        {
            var s = msg ?? "";
            s = Regex.Replace(s, @"(\\\\|[A-Za-z]:\\)[^\s""'()<>|]*", "<path>");   // first: paths contain SIDs and user names
            s = Regex.Replace(s, @"S-1-\d+(-\d+)+", "<sid>");
            s = Regex.Replace(s, @"\{?[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}\}?", "<guid>");
            s = Regex.Replace(s, @"\b0x[0-9a-fA-F]+\b", "<hex>");
            s = Regex.Replace(s, @"\b\d+\b", "#");
            s = Regex.Replace(s, @"\s+", " ").Trim();
            return s.Length > 300 ? s.Substring(0, 300) : s;
        }

        /// <summary>FSLogix codes are Win32 errors (00000005) or HRESULTs (8007054b, 800401e4).</summary>
        public static string DecodeCode(string code)
        {
            if (string.IsNullOrEmpty(code) || !uint.TryParse(code, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint v) || v == 0) return "";
            try
            {
                if ((v & 0xFFFF0000) == 0x80070000) return new Win32Exception((int)(v & 0xFFFF)).Message;
                if (v < 0x10000) return new Win32Exception((int)v).Message;
                var msg = new Win32Exception(unchecked((int)v)).Message;
                return msg.StartsWith("Unknown error", StringComparison.OrdinalIgnoreCase) ? "HRESULT 0x" + v.ToString("x8") : msg;
            }
            catch { return ""; }
        }

        private static void Assess(FslLogGroup g, string msg)
        {
            string text = msg + " " + g.CodeText;
            foreach (var (rx, area, level, hint) in Known)
            {
                if (area != null && !area.IsMatch(g.Area)) continue;
                if (!rx.IsMatch(text)) continue;
                g.Assessment = level; g.Hint = hint; return;
            }
            g.Assessment = FslAssessment.Unknown;
        }

        private static DateTime DateFrom(string fileName, DateTime fallback)
        {
            var m = DateInName.Match(fileName ?? "");
            if (m.Success && DateTime.TryParseExact(m.Value, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)) return d;
            return fallback.Date;
        }
    }

    /// <summary>Recently seen pid -> process name (pids are reused, so each entry keeps its time window).</summary>
    public static class ProcessNameCache
    {
        private static readonly Dictionary<int, List<(string name, DateTime first, DateTime last)>> Seen = new Dictionary<int, List<(string, DateTime, DateTime)>>();
        private static DateTime _lastPrune = DateTime.UtcNow;

        public static void Update(IEnumerable<ProcInfo> procs)
        {
            var now = DateTime.Now;
            lock (Seen)
            {
                foreach (var p in procs)
                {
                    if (p.Pid == 0 || string.IsNullOrEmpty(p.Name)) continue;
                    if (!Seen.TryGetValue(p.Pid, out var list)) Seen[p.Pid] = list = new List<(string, DateTime, DateTime)>();
                    var start = p.Started > DateTime.MinValue ? p.Started : now;
                    int i = list.FindIndex(x => x.name == p.Name && Math.Abs((x.first - start).TotalSeconds) < 2);
                    if (i >= 0) list[i] = (p.Name, list[i].first, now); else list.Add((p.Name, start, now));
                    if (list.Count > 4) list.RemoveAt(0);
                }
                if ((DateTime.UtcNow - _lastPrune).TotalMinutes >= 10)
                {
                    _lastPrune = DateTime.UtcNow;
                    var cutoff = now.AddHours(-26);
                    foreach (var k in Seen.Keys.ToList()) { Seen[k].RemoveAll(x => x.last < cutoff); if (Seen[k].Count == 0) Seen.Remove(k); }
                }
            }
        }

        /// <summary>Name of the process that had this pid at (or close to) the given time, or null.</summary>
        public static string NameOf(int pid, DateTime? at)
        {
            lock (Seen)
            {
                if (!Seen.TryGetValue(pid, out var list) || list.Count == 0) return null;
                if (!at.HasValue) return list[list.Count - 1].name;
                var t = at.Value;
                var hit = list.Where(x => t >= x.first.AddSeconds(-2) && t <= x.last.AddSeconds(10)).Select(x => x.name).FirstOrDefault();
                return hit;
            }
        }
    }
}
