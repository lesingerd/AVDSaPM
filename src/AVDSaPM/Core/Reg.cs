using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Win32;

namespace AVDSaPM.Core
{
    public sealed class RegItem
    {
        public string Path, Name, Kind, Value;
        public Rec ToRec() => new Rec { { "path", Path }, { "name", Name }, { "kind", Kind }, { "value", Value } };
    }

    /// <summary>Read-only registry helpers. Secret-looking values are never read into memory as text.</summary>
    public static class Reg
    {
        public static List<RegItem> Dump(string hklmPath, int depth = 1, int maxValueLen = 2000, Func<string, bool> subkeyFilter = null)
        {
            var list = new List<RegItem>();
            try
            {
                using (var k = Registry.LocalMachine.OpenSubKey(hklmPath, false))
                    if (k != null) Walk(k, "HKLM\\" + hklmPath, depth, maxValueLen, subkeyFilter, list);
            }
            catch (Exception ex) { list.Add(new RegItem { Path = "HKLM\\" + hklmPath, Name = "(error)", Kind = "error", Value = ex.Message }); }
            return list;
        }

        private static void Walk(RegistryKey k, string path, int depth, int maxLen, Func<string, bool> filter, List<RegItem> list)
        {
            if (list.Count > 5000) return;
            foreach (var name in k.GetValueNames())
            {
                try
                {
                    var kind = k.GetValueKind(name);
                    string text;
                    if (Redactor.IsSecretName(name)) text = "<redacted>";
                    else text = Format(k.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames), kind, maxLen);
                    list.Add(new RegItem { Path = path, Name = name.Length == 0 ? "(Default)" : name, Kind = kind.ToString(), Value = text });
                }
                catch { }
            }
            if (depth <= 0) return;
            foreach (var sub in k.GetSubKeyNames())
            {
                if (filter != null && !filter(sub)) continue;
                try
                {
                    using (var sk = k.OpenSubKey(sub, false))
                        if (sk != null) Walk(sk, path + "\\" + sub, depth - 1, maxLen, null, list);
                }
                catch (Exception ex) { list.Add(new RegItem { Path = path + "\\" + sub, Name = "(error)", Kind = "error", Value = ex.Message }); }
            }
        }

        public static string Format(object v, RegistryValueKind kind, int maxLen = 2000)
        {
            string s;
            switch (v)
            {
                case null: return "";
                case string[] arr: s = string.Join("; ", arr); break;
                case byte[] b: s = b.Length <= 32 ? BitConverter.ToString(b) : $"<{b.Length} bytes>"; break;
                case int i: s = i + " (0x" + i.ToString("X") + ")"; break;
                case long l: s = l.ToString(); break;
                default: s = v.ToString(); break;
            }
            s = Redactor.ScrubSecrets(s);
            return s.Length > maxLen ? s.Substring(0, maxLen) + "…" : s;
        }

        public static object Get(string hklmPath, string name)
        {
            try { using (var k = Registry.LocalMachine.OpenSubKey(hklmPath, false)) return k?.GetValue(name); }
            catch { return null; }
        }

        /// <summary>Policy value wins over the regular value (how FSLogix and RDS resolve settings).</summary>
        public static object Effective(string policyPath, string path, string name) => Get(policyPath, name) ?? Get(path, name);

        public static IEnumerable<string> MultiOrList(object v)
        {
            if (v is string[] arr) return arr.SelectMany(a => a.Split(';')).Select(x => x.Trim()).Where(x => x.Length > 0);
            if (v is string s) return s.Split(';').Select(x => x.Trim()).Where(x => x.Length > 0);
            return Enumerable.Empty<string>();
        }
    }
}
