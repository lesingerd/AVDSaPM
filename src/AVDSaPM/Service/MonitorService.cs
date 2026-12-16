using System;
using System.ServiceProcess;
using AVDSaPM.Collectors;
using AVDSaPM.Core;

namespace AVDSaPM.Service
{
    public sealed class MonitorService : ServiceBase
    {
        public const string Name = "AVDSaPM";
        private Engine _engine;

        public MonitorService()
        {
            ServiceName = Name;
            CanHandleSessionChangeEvent = true;
            CanShutdown = true;
            CanStop = true;
            AutoLog = false;
        }

        protected override void OnStart(string[] args)
        {
            RequestAdditionalTime(60000);
            _engine = new Engine(Role.Service, Config.Load());
            Program.CurrentEngine = _engine;
            SelfMonitor.RestartRequested += why =>
            {
                // Exit non-zero: SCM failure actions restart the service with a clean process.
                try { _engine.Stop("self-restart: " + why); } catch { }
                Environment.Exit(3);
            };
            _engine.Start();
        }

        protected override void OnSessionChange(SessionChangeDescription d)
        {
            try
            {
                _engine?.Store?.Write("wts", new Rec { { "reason", d.Reason.ToString() }, { "session", d.SessionId } });
                Log.Info("wts", $"session {d.SessionId}: {d.Reason}");
                _engine?.LogonWatcher?.Poke();
            }
            catch { }
        }

        protected override void OnShutdown() => _engine?.Stop("system shutdown");
        protected override void OnStop() => _engine?.Stop("service stop");
    }
}
