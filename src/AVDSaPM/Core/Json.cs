using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace AVDSaPM.Core
{
    /// <summary>Ordered record that serializes to a single JSON object.</summary>
    public sealed class Rec : IEnumerable<KeyValuePair<string, object>>
    {
        private readonly List<KeyValuePair<string, object>> _f = new List<KeyValuePair<string, object>>(16);
        public Rec Add(string key, object value) { _f.Add(new KeyValuePair<string, object>(key, value)); return this; }
        public object this[string key]
        {
            get { foreach (var kv in _f) if (kv.Key == key) return kv.Value; return null; }
            set
            {
                for (int i = 0; i < _f.Count; i++) if (_f[i].Key == key) { _f[i] = new KeyValuePair<string, object>(key, value); return; }
                _f.Add(new KeyValuePair<string, object>(key, value));
            }
        }
        public int Count => _f.Count;
        public IEnumerator<KeyValuePair<string, object>> GetEnumerator() => _f.GetEnumerator();
        IEnumerator IEnumerable.GetEnumerator() => _f.GetEnumerator();
        public override string ToString() => Json.Serialize(this);
    }

    public static class Json
    {
        public static string Serialize(object o)
        {
            var sb = new StringBuilder(256);
            Write(sb, o, 0);
            return sb.ToString();
        }

        private static void Write(StringBuilder sb, object o, int depth)
        {
            if (depth > 32) { sb.Append("null"); return; }
            switch (o)
            {
                case null: sb.Append("null"); return;
                case string s: Str(sb, s); return;
                case bool b: sb.Append(b ? "true" : "false"); return;
                case DateTime dt: Str(sb, dt.ToString("o", CultureInfo.InvariantCulture)); return;
                case DateTimeOffset dto: Str(sb, dto.ToString("o", CultureInfo.InvariantCulture)); return;
                case TimeSpan ts: sb.Append(ts.TotalSeconds.ToString("0.###", CultureInfo.InvariantCulture)); return;
                case double d: Num(sb, d); return;
                case float f: Num(sb, f); return;
                case decimal m: sb.Append(m.ToString(CultureInfo.InvariantCulture)); return;
                case int _: case long _: case uint _: case ulong _: case short _: case ushort _: case byte _: case sbyte _:
                    sb.Append(Convert.ToString(o, CultureInfo.InvariantCulture)); return;
                case Enum e: Str(sb, e.ToString()); return;
                case Rec r:
                    sb.Append('{');
                    bool first = true;
                    foreach (var kv in r) { if (!first) sb.Append(','); first = false; Str(sb, kv.Key); sb.Append(':'); Write(sb, kv.Value, depth + 1); }
                    sb.Append('}');
                    return;
                case IDictionary dict:
                    sb.Append('{');
                    bool f1 = true;
                    foreach (DictionaryEntry kv in dict) { if (!f1) sb.Append(','); f1 = false; Str(sb, Convert.ToString(kv.Key, CultureInfo.InvariantCulture)); sb.Append(':'); Write(sb, kv.Value, depth + 1); }
                    sb.Append('}');
                    return;
                case IEnumerable en:
                    sb.Append('[');
                    bool f2 = true;
                    foreach (var item in en) { if (!f2) sb.Append(','); f2 = false; Write(sb, item, depth + 1); }
                    sb.Append(']');
                    return;
                default: Str(sb, o.ToString()); return;
            }
        }

        private static void Num(StringBuilder sb, double d)
        {
            if (double.IsNaN(d) || double.IsInfinity(d)) sb.Append("null");
            else sb.Append(Math.Round(d, 3).ToString("0.###", CultureInfo.InvariantCulture));
        }

        private static void Str(StringBuilder sb, string s)
        {
            sb.Append('"');
            foreach (char c in s)
            {
                switch (c)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (c < 0x20) sb.Append("\\u").Append(((int)c).ToString("x4"));
                        else sb.Append(c);
                        break;
                }
            }
            sb.Append('"');
        }

        /// <summary>Parses JSON into Dictionary/object[]/primitives (JavaScriptSerializer). Null on failure.</summary>
        public static object Parse(string text)
        {
            try
            {
                var js = new System.Web.Script.Serialization.JavaScriptSerializer { MaxJsonLength = 64 * 1024 * 1024 };
                return js.DeserializeObject(text);
            }
            catch { return null; }
        }

        /// <summary>Safe path lookup into parsed JSON: Path(obj, "compute", "vmSize").</summary>
        public static object Path(object root, params string[] keys)
        {
            object cur = root;
            foreach (var k in keys)
            {
                if (cur is IDictionary<string, object> d && d.TryGetValue(k, out var v)) cur = v;
                else return null;
            }
            return cur;
        }

        public static string PathStr(object root, params string[] keys) => Convert.ToString(Path(root, keys), CultureInfo.InvariantCulture) ?? "";
    }
}
