using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace AVDSaPM.Core
{
    /// <summary>
    /// Masks identifying values (host, user, domain, client names, SIDs, IPs, GUIDs, UNC servers,
    /// e-mail addresses) in UI text. Used for screenshots and for sharing screens publicly.
    /// Also provides <see cref="IsSecretName"/> / <see cref="ScrubSecrets"/> which are applied to
    /// collected data unconditionally so secrets never reach disk.
    /// </summary>
    public static class Redactor
    {
        public static volatile bool Enabled;
        private static readonly object Gate = new object();
        private static Dictionary<string, string> _tokens = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        private static Regex _tokenRegex;

        private static readonly Regex Sid = new Regex(@"S-1-(5-21|12-1)(-\d+){3,5}", RegexOptions.Compiled);
        private static readonly Regex Guid = new Regex(@"\b[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}\b", RegexOptions.Compiled);
        private static readonly Regex Ipv4 = new Regex(@"\b(25[0-5]|2[0-4]\d|1?\d?\d)(\.(25[0-5]|2[0-4]\d|1?\d?\d)){3}\b", RegexOptions.Compiled);
        private static readonly Regex Ipv6 = new Regex(@"\b(?:[0-9a-fA-F]{1,4}:){3,7}[0-9a-fA-F]{1,4}\b", RegexOptions.Compiled);
        private static readonly Regex Unc = new Regex(@"\\\\[A-Za-z0-9_.\-]+", RegexOptions.Compiled);
        private static readonly Regex LongHex = new Regex(@"\b[0-9a-fA-F]{24,}\b", RegexOptions.Compiled);
        private static readonly Regex Email = new Regex(@"[A-Za-z0-9._%+\-]+@[A-Za-z0-9.\-]+\.[A-Za-z]{2,}", RegexOptions.Compiled);
        private static readonly Regex UserPath = new Regex(@"(?i)(\\Users\\)[^\\""\s]+", RegexOptions.Compiled);
        private static readonly Regex AzureHost = new Regex(@"(?i)\b[a-z0-9\-]+\.(file|blob)\.core\.windows\.net\b", RegexOptions.Compiled);

        static Redactor()
        {
            AddToken(Environment.MachineName, "host");
            AddToken(Environment.UserName, "user");
            AddToken(Environment.UserDomainName, "domain");
        }

        public static void AddToken(string value, string label)
        {
            if (string.IsNullOrWhiteSpace(value)) return;
            value = value.Trim();
            if (value.Length < 3) return;                      // too short to replace safely
            var common = new[] { "SYSTEM", "LOCAL SERVICE", "NETWORK SERVICE", "WORKGROUP", "NT AUTHORITY", "Console", "Services" };
            if (common.Any(c => c.Equals(value, StringComparison.OrdinalIgnoreCase))) return;
            lock (Gate)
            {
                if (_tokens.ContainsKey(value)) return;
                var copy = new Dictionary<string, string>(_tokens, StringComparer.OrdinalIgnoreCase) { [value] = label };
                _tokens = copy;
                var pattern = string.Join("|", copy.Keys.OrderByDescending(k => k.Length).Select(Regex.Escape));
                _tokenRegex = new Regex(@"(?<![A-Za-z0-9])(" + pattern + @")(?![A-Za-z0-9])", RegexOptions.IgnoreCase | RegexOptions.Compiled);
            }
        }

        public static string Apply(string s)
        {
            if (!Enabled || string.IsNullOrEmpty(s)) return s;
            try
            {
                var tokens = _tokens; var rx = _tokenRegex;
                s = Email.Replace(s, "<email>");
                s = AzureHost.Replace(s, "<storage>.$1.core.windows.net");
                s = Unc.Replace(s, @"\\<server>");
                s = UserPath.Replace(s, "$1<user>");
                if (rx != null) s = rx.Replace(s, m => "<" + (tokens.TryGetValue(m.Value, out var l) ? l : "x") + ">");
                s = Sid.Replace(s, "S-1-5-21-<sid>");
                s = Guid.Replace(s, "<guid>");
                s = LongHex.Replace(s, "<hex>");
                s = Ipv4.Replace(s, "<ip>");
                s = Ipv6.Replace(s, "<ip6>");
                return s;
            }
            catch { return "<redacted>"; }
        }

        private static readonly string[] SecretWords = { "token", "secret", "password", "pwd", "accountkey", "sas", "credential", "key" };
        private static readonly string[] NotSecret = { "keyboard", "keepalive", "hotkey", "keys", "monkey" };

        /// <summary>True for registry value / property names that may hold secrets.</summary>
        public static bool IsSecretName(string name)
        {
            if (string.IsNullOrEmpty(name)) return false;
            var n = name.ToLowerInvariant();
            if (NotSecret.Any(x => n.Contains(x))) return false;
            return SecretWords.Any(w => n.Contains(w));
        }

        private static readonly Regex ConnSecret = new Regex(@"(?i)(AccountKey|SharedAccessSignature|sig|SecretKey|Password|pwd)\s*=\s*[^;&\s""]+", RegexOptions.Compiled);

        /// <summary>Removes secret material from connection strings / URLs. Always applied to collected data.</summary>
        public static string ScrubSecrets(string s)
        {
            if (string.IsNullOrEmpty(s)) return s;
            return ConnSecret.Replace(s, m => m.Groups[1].Value + "=<removed>");
        }
    }
}
