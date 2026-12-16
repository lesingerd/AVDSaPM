using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace AVDSaPM.Core
{
    /// <summary>
    /// Flat key=value configuration (AVDSaPM.ini) stored next to the exe. Unknown keys are kept
    /// on save. Every key has a safe default so a missing/corrupt file never stops the tool.
    /// </summary>
    public sealed class Config
    {
        public const string FileName = "AVDSaPM.ini";
        private readonly Dictionary<string, string> _values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        public static string ExePath => System.Reflection.Assembly.GetExecutingAssembly().Location;
        public static string ExeDir => Path.GetDirectoryName(ExePath);
        public static string ProgramDataDir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "AVDSaPM");
        public static string StateDir => Path.Combine(ProgramDataDir, "state");
        public string LoadedFrom { get; private set; }

        public static readonly (string Key, string Default, string Help)[] Known =
        {
            ("SharePath", "", "UNC path mirrored with every record, e.g. \\\\server\\share\\avdsapm"),
            ("DataRoot", "", "Preferred local data folder (default %ProgramData%\\AVDSaPM\\data)"),
            ("SampleSeconds", "5", "System + process sampling interval"),
            ("CounterSeconds", "15", "Performance counter (disk, SMB, RDP, input delay) interval"),
            ("AtomSeconds", "30", "Atom table scan interval (agent)"),
            ("EventSeconds", "30", "Event log polling interval"),
            ("SlowSeconds", "60", "Services, FSLogix, storage probe, pool tags interval"),
            ("ProcessTopN", "15", "Processes written per category every ProcessWriteSeconds"),
            ("ProcessWriteSeconds", "30", "How often the top-N process list is written"),
            ("FullProcessListMinutes", "15", "How often the complete process list is written"),
            ("RetentionDays", "14", "Local data retention"),
            ("MaxLocalMB", "2048", "Local data size cap (oldest files pruned first)"),
            ("ShareRetentionDays", "30", "Share retention for this host's folder (0 = never prune)"),
            ("MinFreeMB", "200", "Do not write to a disk with less free space than this"),
            ("WriteTimeoutSeconds", "10", "A write slower than this marks the sink stalled"),
            ("LogonTraceSeconds", "300", "Per-second logon trace length (service)"),
            ("BlackScreenSeconds", "60", "Shell not ready after this long => suspected black screen"),
            ("SessionAgent", "Tray", "Service launches an agent in each session: Tray | Headless | Off"),
            ("ProcessPriority", "AboveNormal", "Normal | AboveNormal | High"),
            ("ImdsEnabled", "true", "Query Azure Instance Metadata Service (169.254.169.254) / Arc HIMDS (localhost:40342)"),
            ("Platform", "auto", "Hosting platform: auto | Azure | AzureLocal | OnPrem (override when detection is wrong)"),
            ("AvdProbes", "true", "Probe AVD control-plane endpoints (from the AVD agent registry) for DNS / TCP 443 reachability"),
            ("Balloons", "true", "Tray balloon notifications for critical alerts"),
            ("AtomWarnPct", "60", "Atom table warning threshold %"),
            ("AtomCritPct", "80", "Atom table critical threshold % (also triggers atom name dump)"),
            ("CommitWarnPct", "85", "Commit charge warning %"),
            ("CommitCritPct", "95", "Commit charge critical %"),
            ("AvailableMBWarn", "1024", "Available physical memory warning (MB)"),
            ("DiskLatencyWarnMs", "50", "Disk average latency warning (ms)"),
            ("SmbLatencyWarnMs", "50", "SMB client share latency warning (ms)"),
            ("RdpRttWarnMs", "150", "RDP round-trip warning (ms)"),
            ("InputDelayWarnMs", "500", "User input delay warning (ms)"),
            ("SelfMaxPrivateMB", "600", "Self-restart if own private bytes exceed this"),
            ("SelfMaxHandles", "8000", "Self-restart if own handle count exceeds this"),
            ("Redact", "false", "Start the UI with redaction enabled"),
        };

        public static Config Load(TextWriter diag = null)
        {
            var c = new Config();
            foreach (var k in Known) c._values[k.Key] = k.Default;
            foreach (var path in new[] { Path.Combine(ProgramDataDir, FileName), Path.Combine(ExeDir, FileName) })
            {
                // Exe-folder file is read last so it wins (it is the documented location).
                try
                {
                    if (!File.Exists(path)) continue;
                    foreach (var raw in File.ReadAllLines(path))
                    {
                        var line = raw.Trim();
                        if (line.Length == 0 || line[0] == '#' || line[0] == ';' || line[0] == '[') continue;
                        int eq = line.IndexOf('=');
                        if (eq <= 0) continue;
                        c._values[line.Substring(0, eq).Trim()] = line.Substring(eq + 1).Trim();
                    }
                    c.LoadedFrom = path;
                }
                catch (Exception ex) { diag?.WriteLine("config read failed: " + path + ": " + ex.Message); }
            }
            return c;
        }

        public string Get(string key) => _values.TryGetValue(key, out var v) ? v : "";
        public void Set(string key, string value) => _values[key] = value ?? "";

        public int GetInt(string key, int min = int.MinValue, int max = int.MaxValue)
        {
            if (!int.TryParse(Get(key), NumberStyles.Integer, CultureInfo.InvariantCulture, out int v))
                int.TryParse(Known.FirstOrDefault(k => k.Key.Equals(key, StringComparison.OrdinalIgnoreCase)).Default, out v);
            return Math.Max(min, Math.Min(max, v));
        }

        public bool GetBool(string key)
        {
            var v = Get(key).Trim().ToLowerInvariant();
            return v == "1" || v == "true" || v == "yes" || v == "on";
        }

        public string SharePath => Get("SharePath").Trim().Trim('"');

        /// <summary>Persists one key. Tries next to the exe first, then %ProgramData%\AVDSaPM.</summary>
        public string Save(string key, string value)
        {
            Set(key, value);
            foreach (var path in new[] { Path.Combine(ExeDir, FileName), Path.Combine(ProgramDataDir, FileName) })
            {
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(path));
                    var lines = File.Exists(path) ? File.ReadAllLines(path).ToList() : NewFileHeader();
                    bool found = false;
                    for (int i = 0; i < lines.Count; i++)
                    {
                        var t = lines[i].TrimStart();
                        int eq = t.IndexOf('=');
                        if (eq > 0 && t.Substring(0, eq).Trim().Equals(key, StringComparison.OrdinalIgnoreCase))
                        { lines[i] = key + "=" + value; found = true; }
                    }
                    if (!found) lines.Add(key + "=" + value);
                    var tmp = path + ".tmp";
                    File.WriteAllLines(tmp, lines, new UTF8Encoding(false));
                    if (File.Exists(path)) File.Replace(tmp, path, null); else File.Move(tmp, path);
                    return path;
                }
                catch { /* try next location */ }
            }
            return null;
        }

        public static List<string> NewFileHeader()
        {
            var l = new List<string> { "# AVDSaPM configuration. key=value, one per line. Delete a line to use the default.", "#" };
            foreach (var k in Known) l.Add("# " + k.Key + " (default " + (k.Default.Length == 0 ? "empty" : k.Default) + "): " + k.Help);
            return l;
        }

        public IEnumerable<KeyValuePair<string, string>> All() => _values.OrderBy(k => k.Key);
    }
}
