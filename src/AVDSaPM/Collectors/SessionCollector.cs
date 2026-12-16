using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using AVDSaPM.Core;

namespace AVDSaPM.Collectors
{
    public sealed class SessionInfo
    {
        public int SessionId;
        public string WinStation, User, Domain, State, ClientName, ClientAddress, ClientDisplay;
        public int ClientBuild, Protocol;
        public DateTime? LogonTime, ConnectTime, DisconnectTime, LastInputTime;
        public double IdleMinutes => LastInputTime.HasValue ? Math.Max(0, (DateTime.Now - LastInputTime.Value).TotalMinutes) : double.NaN;
        public string Account => string.IsNullOrEmpty(User) ? "" : (string.IsNullOrEmpty(Domain) ? User : Domain + "\\" + User);
    }

    /// <summary>Remote Desktop / AVD sessions via WTS APIs (no admin required).</summary>
    public sealed class SessionCollector : Collector
    {
        public override string Name => "sessions";
        public override int IntervalSeconds(Config c) => 15;
        public override int TimeoutSeconds => 30;
        private string _lastSig = "";
        private DateTime _lastWrite = DateTime.MinValue;

        private static readonly string[] States = { "Active", "Connected", "ConnectQuery", "Shadow", "Disconnected", "Idle", "Listen", "Reset", "Down", "Init" };

        public static List<SessionInfo> Enumerate()
        {
            var list = new List<SessionInfo>();
            if (!Native.WTSEnumerateSessions(IntPtr.Zero, 0, 1, out IntPtr p, out int count)) return list;
            try
            {
                int size = Marshal.SizeOf(typeof(Native.WTS_SESSION_INFO));
                for (int i = 0; i < count; i++)
                {
                    var si = (Native.WTS_SESSION_INFO)Marshal.PtrToStructure(new IntPtr(p.ToInt64() + i * size), typeof(Native.WTS_SESSION_INFO));
                    var s = new SessionInfo
                    {
                        SessionId = si.SessionId, WinStation = Marshal.PtrToStringUni(si.pWinStationName),
                        State = si.State >= 0 && si.State < States.Length ? States[si.State] : si.State.ToString(),
                    };
                    if (s.State == "Listen") continue;
                    s.User = QueryString(s.SessionId, Native.WTSUserName);
                    s.Domain = QueryString(s.SessionId, Native.WTSDomainName);
                    s.ClientName = QueryString(s.SessionId, Native.WTSClientName);
                    s.ClientBuild = QueryInt(s.SessionId, Native.WTSClientBuildNumber);
                    s.Protocol = QueryShort(s.SessionId, Native.WTSClientProtocolType);
                    s.ClientAddress = QueryAddress(s.SessionId);
                    s.ClientDisplay = QueryDisplay(s.SessionId);
                    QueryTimes(s);
                    Redactor.AddToken(s.User, "user");
                    Redactor.AddToken(s.ClientName, "client");
                    Redactor.AddToken(s.Domain, "domain");
                    list.Add(s);
                }
            }
            finally { Native.WTSFreeMemory(p); }
            return list;
        }

        private static string QueryString(int id, int cls)
        {
            if (!Native.WTSQuerySessionInformation(IntPtr.Zero, id, cls, out IntPtr b, out _)) return "";
            try { return Marshal.PtrToStringUni(b) ?? ""; } finally { Native.WTSFreeMemory(b); }
        }

        private static int QueryInt(int id, int cls)
        {
            if (!Native.WTSQuerySessionInformation(IntPtr.Zero, id, cls, out IntPtr b, out int n)) return 0;
            try { return n >= 4 ? Marshal.ReadInt32(b) : 0; } finally { Native.WTSFreeMemory(b); }
        }

        private static int QueryShort(int id, int cls)
        {
            if (!Native.WTSQuerySessionInformation(IntPtr.Zero, id, cls, out IntPtr b, out int n)) return 0;
            try { return n >= 2 ? Marshal.ReadInt16(b) : 0; } finally { Native.WTSFreeMemory(b); }
        }

        private static string QueryAddress(int id)
        {
            if (!Native.WTSQuerySessionInformation(IntPtr.Zero, id, Native.WTSClientAddress, out IntPtr b, out int n)) return "";
            try
            {
                if (n < 24) return "";
                int family = Marshal.ReadInt32(b);
                var bytes = new byte[20];
                Marshal.Copy(new IntPtr(b.ToInt64() + 4), bytes, 0, 20);
                if (family == 2) return $"{bytes[2]}.{bytes[3]}.{bytes[4]}.{bytes[5]}";
                if (family == 23) return string.Join(":", Enumerable.Range(0, 8).Select(i => (bytes[2 + i * 2] << 8 | bytes[3 + i * 2]).ToString("x")));
                return "";
            }
            finally { Native.WTSFreeMemory(b); }
        }

        private static string QueryDisplay(int id)
        {
            if (!Native.WTSQuerySessionInformation(IntPtr.Zero, id, Native.WTSClientDisplay, out IntPtr b, out int n)) return "";
            try
            {
                if (n < 12) return "";
                int w = Marshal.ReadInt32(b), h = Marshal.ReadInt32(b, 4), d = Marshal.ReadInt32(b, 8);
                return w > 0 ? $"{w}x{h}" + (d > 0 ? $" ({d}-bit class)" : "") : "";
            }
            finally { Native.WTSFreeMemory(b); }
        }

        private static void QueryTimes(SessionInfo s)
        {
            if (!Native.WTSQuerySessionInformation(IntPtr.Zero, s.SessionId, Native.WTSSessionInfo, out IntPtr b, out int n)) return;
            try
            {
                if (n < Marshal.SizeOf(typeof(Native.WTSINFO))) return;
                var info = (Native.WTSINFO)Marshal.PtrToStructure(b, typeof(Native.WTSINFO));
                s.LogonTime = Ft(info.LogonTime); s.ConnectTime = Ft(info.ConnectTime);
                s.DisconnectTime = Ft(info.DisconnectTime); s.LastInputTime = Ft(info.LastInputTime);
            }
            finally { Native.WTSFreeMemory(b); }
        }

        private static DateTime? Ft(long ft)
        {
            if (ft <= 0) return null;
            try { return DateTime.FromFileTime(ft); } catch { return null; }
        }

        public override void Collect(Engine e)
        {
            var list = Enumerate();
            e.State.Sessions = list;
            var sig = string.Join("|", list.Select(s => s.SessionId + s.State + s.User + s.LogonTime + s.ConnectTime));
            if (!e.OwnsSystemData && e.Role == Role.Agent) return;
            if (sig != _lastSig || (DateTime.UtcNow - _lastWrite).TotalMinutes >= 5)
            {
                _lastSig = sig; _lastWrite = DateTime.UtcNow;
                e.Store.Write("session", new Rec { { "sessions", list.Select(ToRec).ToList() } });
            }
        }

        public static Rec ToRec(SessionInfo s) => new Rec
        {
            { "id", s.SessionId }, { "winstation", s.WinStation }, { "state", s.State }, { "user", s.Account }, { "client", s.ClientName },
            { "clientIp", s.ClientAddress }, { "clientBuild", s.ClientBuild }, { "display", s.ClientDisplay }, { "protocol", s.Protocol },
            { "logon", s.LogonTime }, { "connect", s.ConnectTime }, { "disconnect", s.DisconnectTime }, { "lastInput", s.LastInputTime },
        };
    }
}
