using System;
using System.Collections.Generic;
using System.Diagnostics;

namespace AVDSaPM.Core
{
    public enum LogLevel { Debug, Info, Warn, Error }

    public sealed class LogEntry
    {
        public DateTime Time; public LogLevel Level; public string Source; public string Message;
        public override string ToString() => $"{Time:HH:mm:ss} {Level,-5} [{Source}] {Message}";
    }

    /// <summary>
    /// Internal diagnostics log. Keeps the last entries in memory (for the UI) and forwards to the
    /// data store's "log" stream once it exists. Never throws.
    /// </summary>
    public static class Log
    {
        private static readonly object Gate = new object();
        private static readonly Queue<LogEntry> Recent = new Queue<LogEntry>();
        private static readonly List<LogEntry> Pending = new List<LogEntry>();
        private const int MaxRecent = 1000;
        private static DataStore _store;
        public static bool Verbose;

        public static void Attach(DataStore store)
        {
            List<LogEntry> flush;
            lock (Gate) { _store = store; flush = new List<LogEntry>(Pending); Pending.Clear(); }
            foreach (var e in flush) Forward(store, e);
        }

        public static void Detach() { lock (Gate) _store = null; }

        public static void Debug(string src, string msg) { if (Verbose) Write(LogLevel.Debug, src, msg); }
        public static void Info(string src, string msg) => Write(LogLevel.Info, src, msg);
        public static void Warn(string src, string msg) => Write(LogLevel.Warn, src, msg);
        public static void Error(string src, string msg) => Write(LogLevel.Error, src, msg);
        public static void Error(string src, string msg, Exception ex) => Write(LogLevel.Error, src, msg + ": " + Describe(ex));

        public static string Describe(Exception ex)
        {
            if (ex == null) return "";
            var s = ex.GetType().Name + ": " + ex.Message;
            if (ex.InnerException != null) s += " -> " + ex.InnerException.GetType().Name + ": " + ex.InnerException.Message;
            var st = ex.StackTrace;
            if (!string.IsNullOrEmpty(st))
            {
                var lines = st.Split('\n');
                s += " @ " + string.Join(" | ", lines, 0, Math.Min(4, lines.Length)).Replace("\r", "").Trim();
            }
            return s;
        }

        public static void Write(LogLevel level, string src, string msg)
        {
            try
            {
                var e = new LogEntry { Time = DateTime.Now, Level = level, Source = src, Message = msg };
                DataStore store;
                lock (Gate)
                {
                    Recent.Enqueue(e);
                    while (Recent.Count > MaxRecent) Recent.Dequeue();
                    store = _store;
                    if (store == null && Pending.Count < 2000) Pending.Add(e);
                }
                System.Diagnostics.Debug.WriteLine(e.ToString());
                if (Program.ConsoleAttached) Console.WriteLine(e.ToString());
                if (store != null) Forward(store, e);
            }
            catch { /* logging must never fail the caller */ }
        }

        private static void Forward(DataStore store, LogEntry e)
        {
            try
            {
                store.Write("log", new Rec { { "level", e.Level.ToString() }, { "src", e.Source }, { "msg", e.Message } }, e.Time);
            }
            catch { }
        }

        public static LogEntry[] Snapshot() { lock (Gate) return Recent.ToArray(); }

        /// <summary>Last-resort Windows event log write (Application log), used for fatal errors.</summary>
        public static void EventLogFallback(string msg, EventLogEntryType type)
        {
            try
            {
                using (var el = new EventLog("Application"))
                {
                    el.Source = EventLog.SourceExists("AVDSaPM") ? "AVDSaPM" : "Application";
                    el.WriteEntry("AVDSaPM: " + msg, type, 9000);
                }
            }
            catch { }
        }
    }
}
