using System;
using System.Diagnostics;
using System.Runtime;
using System.Threading.Tasks;

namespace AVDSaPM.Core
{
    /// <summary>Process-wide safety nets: unhandled exceptions, OOM reserve, priority.</summary>
    public static class Hardening
    {
        private static byte[] _reserve = new byte[4 * 1024 * 1024];
        private static bool _installed;
        public static long UnhandledCount;

        public static void Install()
        {
            if (_installed) return;
            _installed = true;
            for (int i = 0; i < _reserve.Length; i += 4096) _reserve[i] = 1; // commit the reserve now
            AppDomain.CurrentDomain.UnhandledException += (s, e) =>
            {
                UnhandledCount++;
                var ex = e.ExceptionObject as Exception;
                Log.Error("fatal", "unhandled exception (terminating=" + e.IsTerminating + ")", ex);
                Log.EventLogFallback("Unhandled exception: " + Log.Describe(ex), EventLogEntryType.Error);
                try { Program.CurrentEngine?.Store?.Dispose(); } catch { }
            };
            TaskScheduler.UnobservedTaskException += (s, e) =>
            {
                UnhandledCount++;
                Log.Error("task", "unobserved task exception", e.Exception);
                e.SetObserved();
            };
            try { GCSettings.LatencyMode = GCLatencyMode.SustainedLowLatency; } catch { }
        }

        public static void OnOutOfMemory(string where, Exception ex)
        {
            // Release the reserve so the failure can be logged, then try to rebuild it later.
            _reserve = null;
            GC.Collect();
            Log.Error(where, "OutOfMemory - commit charge may be exhausted", ex);
            try { _reserve = new byte[4 * 1024 * 1024]; } catch { }
        }

        public static void SetPriority(string value)
        {
            try
            {
                var p = Process.GetCurrentProcess();
                switch ((value ?? "").Trim().ToLowerInvariant())
                {
                    case "normal": p.PriorityClass = ProcessPriorityClass.Normal; break;
                    case "high": p.PriorityClass = ProcessPriorityClass.High; break;
                    default: p.PriorityClass = ProcessPriorityClass.AboveNormal; break;
                }
            }
            catch (Exception ex) { Log.Warn("hardening", "priority: " + ex.Message); }
        }
    }
}
