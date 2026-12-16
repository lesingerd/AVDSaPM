using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Principal;
using AVDSaPM.Collectors;
using AVDSaPM.Service;

namespace AVDSaPM.Core
{
    public enum Role { Service, Agent, Console, Snapshot }

    /// <summary>Latest results from every collector, read by the UI, alerts and snapshots.</summary>
    public sealed class State
    {
        public volatile SystemSample System;
        public volatile ProcessSnapshot Processes;
        public volatile List<SessionInfo> Sessions = new List<SessionInfo>();
        public volatile CounterSnapshot Counters;
        public volatile AtomSnapshot Atoms;
        public volatile ShellSnapshot Shell;
        public volatile TcpSnapshot Tcp;
        public volatile ServiceSnapshot Services;
        public volatile FslogixSnapshot Fslogix;
        public volatile StorageProbeSnapshot StorageProbes;
        public volatile AvdSnapshot Avd;
        public volatile AzureSnapshot Azure;
        public volatile PlatformInfo Platform;
        public volatile PoolSnapshot Pools;
        public volatile LeakSnapshot Leaks;
        public readonly EventBuffer Events = new EventBuffer(1500);
        public readonly LogonTraceStore Logons = new LogonTraceStore();
    }

    /// <summary>Owns configuration, storage, collectors, alerts and state for one process role.</summary>
    public sealed class Engine : IDisposable
    {
        public Role Role { get; }
        public Config Config { get; }
        public DataStore Store { get; private set; }
        public Scheduler Scheduler { get; private set; }
        public AlertEngine Alerts { get; private set; }
        public State State { get; } = new State();
        public History History { get; } = new History(4 * 720); // 4 h at 5 s
        public int SessionId { get; }
        public string UserName { get; } = Environment.UserName;
        public bool IsAdmin { get; }
        public bool IsSystem { get; }
        public string RoleTag { get; }
        public DateTime StartedUtc { get; } = DateTime.UtcNow;
        public bool Headless { get; set; }
        public string Version => typeof(Engine).Assembly.GetName().Version.ToString(3);
        public LogonWatcher LogonWatcher { get; private set; }

        public Engine(Role role, Config cfg)
        {
            Role = role; Config = cfg;
            Native.ProcessIdToSessionId(Process.GetCurrentProcess().Id, out int sid);
            SessionId = sid;
            try
            {
                using (var id = WindowsIdentity.GetCurrent())
                {
                    IsAdmin = new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
                    IsSystem = id.User != null && id.User.IsWellKnown(WellKnownSidType.LocalSystemSid);
                }
            }
            catch { }
            string safeUser = new string(UserName.Select(ch => char.IsLetterOrDigit(ch) || ch == '.' || ch == '-' || ch == '_' ? ch : '_').ToArray());
            switch (role)
            {
                case Role.Service: RoleTag = "svc"; break;
                case Role.Snapshot: RoleTag = "snap"; break;
                case Role.Console: RoleTag = IsSystem ? "svc-console" : "con-s" + sid + "-" + safeUser; break;
                default: RoleTag = "s" + sid + "-" + safeUser; break;
            }
        }

        /// <summary>True when this process runs inside an interactive user session (atoms/shell visible).</summary>
        public bool InUserSession => SessionId != 0;

        /// <summary>True for the processes that own system-wide data on this host.</summary>
        public bool OwnsSystemData => Role == Role.Service || Role == Role.Snapshot || Role == Role.Console || !ServicePresent;

        private DateTime _svcCheckUtc; private bool _svcPresent;
        /// <summary>Agent: is the AVDSaPM service running (fresh heartbeat)? Then it skips duplicate system-wide writes.</summary>
        public bool ServicePresent
        {
            get
            {
                if (Role == Role.Service) return true;
                if ((DateTime.UtcNow - _svcCheckUtc).TotalSeconds < 20) return _svcPresent;
                _svcCheckUtc = DateTime.UtcNow;
                try
                {
                    var f = Path.Combine(Config.StateDir, "service.json");
                    _svcPresent = File.Exists(f) && (DateTime.UtcNow - File.GetLastWriteTimeUtc(f)).TotalSeconds < 120;
                }
                catch { _svcPresent = false; }
                return _svcPresent;
            }
        }

        public void Start()
        {
            Hardening.Install();
            Hardening.SetPriority(Config.Get("ProcessPriority"));
            Store = new DataStore(Config, RoleTag);
            Store.Notice += m => Log.Info("store", m);
            Log.Attach(Store);
            Alerts = new AlertEngine(this);

            Store.Write("lifecycle", new Rec
            {
                { "event", "start" }, { "version", Version }, { "role", Role.ToString() }, { "pid", Process.GetCurrentProcess().Id },
                { "session", SessionId }, { "user", UserName }, { "admin", IsAdmin }, { "system", IsSystem }, { "headless", Headless },
                { "os", Environment.OSVersion.VersionString }, { "clr", Environment.Version.ToString() }, { "is64", Environment.Is64BitProcess },
                { "exe", Config.ExePath }, { "config", Config.LoadedFrom }, { "share", Config.SharePath }, { "candidates", Store.Candidates },
            });
            Log.Info("engine", $"AVDSaPM {Version} starting as {Role} (session {SessionId}, admin={IsAdmin}, system={IsSystem})");

            Scheduler = new Scheduler(this);
            Scheduler.Add(new PlatformCollector());
            Scheduler.Add(new SystemCollector());
            Scheduler.Add(new ProcessCollector());
            Scheduler.Add(new SessionCollector());
            Scheduler.Add(new CounterCollector());
            Scheduler.Add(new AtomCollector());
            Scheduler.Add(new ShellCollector());
            Scheduler.Add(new TcpCollector());
            Scheduler.Add(new ServicesCollector());
            Scheduler.Add(new FslogixCollector());
            Scheduler.Add(new StorageProbeCollector());
            Scheduler.Add(new AvdCollector());
            Scheduler.Add(new AzureCollector());
            Scheduler.Add(new EventCollector());
            Scheduler.Add(new PoolTagCollector());
            Scheduler.Add(new LeakAnalyzer());
            Scheduler.Add(new SelfMonitor());
            if (Role == Role.Service || Role == Role.Console)
            {
                LogonWatcher = new LogonWatcher();
                Scheduler.Add(LogonWatcher);
            }
            if (Role == Role.Service) Scheduler.Add(new AgentSupervisor());
            Scheduler.Start();
        }

        public void Stop(string reason)
        {
            try
            {
                Log.Info("engine", "stopping: " + reason);
                Store?.Write("lifecycle", new Rec { { "event", "stop" }, { "reason", reason }, { "uptimeSec", (DateTime.UtcNow - StartedUtc).TotalSeconds } });
                Scheduler?.Dispose();
                Log.Detach();
                Store?.Dispose();
            }
            catch { }
        }

        public void Dispose() => Stop("dispose");

        /// <summary>User-placed marker ("black screen now", "slow now") with free text.</summary>
        public void Mark(string kind, string note)
        {
            Store.Write("markers", new Rec { { "kind", kind }, { "note", note }, { "session", SessionId }, { "user", UserName } });
            Log.Info("marker", kind + ": " + note);
        }
    }
}
