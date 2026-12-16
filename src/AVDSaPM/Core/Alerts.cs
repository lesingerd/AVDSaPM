using System;
using System.Collections.Generic;
using System.Linq;

namespace AVDSaPM.Core
{
    public enum AlertSeverity { Info, Warning, Critical }

    public sealed class Alert
    {
        public string Key, Category, Message;
        public AlertSeverity Severity;
        public DateTime FirstUtc, LastUtc, LastWrittenUtc;
        public int Count;
        public bool Active;
    }

    /// <summary>De-duplicating, rate-limited alert state. Writes raise/clear transitions to "alerts".</summary>
    public sealed class AlertEngine
    {
        private readonly Engine _e;
        private readonly Dictionary<string, Alert> _alerts = new Dictionary<string, Alert>();
        private readonly LinkedList<Alert> _history = new LinkedList<Alert>();
        public event Action<Alert> Raised;

        public AlertEngine(Engine e) { _e = e; }

        public void Raise(string key, AlertSeverity sev, string category, string message)
        {
            Alert a; bool isNew = false, escalate = false, rewrite = false;
            lock (_alerts)
            {
                if (!_alerts.TryGetValue(key, out a) || !a.Active)
                {
                    a = new Alert { Key = key, Category = category, FirstUtc = DateTime.UtcNow, Active = true };
                    _alerts[key] = a; isNew = true;
                    _history.AddFirst(a); while (_history.Count > 300) _history.RemoveLast();
                }
                escalate = !isNew && sev > a.Severity;
                a.Severity = sev; a.Message = message; a.LastUtc = DateTime.UtcNow; a.Count++;
                rewrite = isNew || escalate || (DateTime.UtcNow - a.LastWrittenUtc).TotalMinutes >= 15;
                if (rewrite) a.LastWrittenUtc = DateTime.UtcNow;
            }
            if (rewrite)
            {
                _e.Store?.Write("alerts", new Rec { { "event", isNew ? "raised" : escalate ? "escalated" : "ongoing" }, { "key", key },
                    { "severity", sev.ToString() }, { "category", category }, { "message", message }, { "count", a.Count } });
                if (isNew) Log.Write(sev == AlertSeverity.Critical ? LogLevel.Error : LogLevel.Warn, "alert", category + ": " + message);
            }
            if (isNew || escalate) { try { Raised?.Invoke(a); } catch { } }
        }

        public void Clear(string key)
        {
            Alert a;
            lock (_alerts) { if (!_alerts.TryGetValue(key, out a) || !a.Active) return; a.Active = false; a.LastUtc = DateTime.UtcNow; }
            _e.Store?.Write("alerts", new Rec { { "event", "cleared" }, { "key", key }, { "severity", a.Severity.ToString() },
                { "category", a.Category }, { "message", a.Message }, { "durationSec", (a.LastUtc - a.FirstUtc).TotalSeconds } });
        }

        /// <summary>Clears active alerts whose key starts with prefix and is not in keep.</summary>
        public void ClearStale(string prefix, HashSet<string> keep)
        {
            List<string> stale;
            lock (_alerts) stale = _alerts.Values.Where(a => a.Active && a.Key.StartsWith(prefix, StringComparison.Ordinal) && !keep.Contains(a.Key)).Select(a => a.Key).ToList();
            foreach (var k in stale) Clear(k);
        }

        /// <summary>Raise when <paramref name="condition"/>, otherwise clear.</summary>
        public void Check(string key, bool condition, AlertSeverity sev, string category, Func<string> message)
        {
            if (condition) Raise(key, sev, category, message()); else Clear(key);
        }

        /// <summary>Two-level threshold helper (higher is worse).</summary>
        public void Threshold(string key, double value, double warn, double crit, string category, Func<string> message)
        {
            if (double.IsNaN(value)) return;
            if (value >= crit) Raise(key, AlertSeverity.Critical, category, message());
            else if (value >= warn) Raise(key, AlertSeverity.Warning, category, message());
            else Clear(key);
        }

        public List<Alert> Active() { lock (_alerts) return _alerts.Values.Where(a => a.Active).OrderByDescending(a => a.Severity).ThenByDescending(a => a.LastUtc).ToList(); }
        public List<Alert> Recent() { lock (_alerts) return _history.ToList(); }
        public AlertSeverity Worst() { lock (_alerts) return _alerts.Values.Where(a => a.Active).Select(a => a.Severity).DefaultIfEmpty(AlertSeverity.Info).Max(); }
    }
}
