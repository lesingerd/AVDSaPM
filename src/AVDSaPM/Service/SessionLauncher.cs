using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using AVDSaPM.Core;

namespace AVDSaPM.Service
{
    /// <summary>Starts a process as the user of a session on its interactive desktop (service / LocalSystem only).</summary>
    public static class SessionLauncher
    {
        public static int Launch(int sessionId, string exe, string args, out string error)
        {
            error = "";
            IntPtr userToken = IntPtr.Zero, primary = IntPtr.Zero, env = IntPtr.Zero;
            try
            {
                if (!Native.WTSQueryUserToken(sessionId, out userToken)) { error = "WTSQueryUserToken: " + new Win32Exception(Marshal.GetLastWin32Error()).Message; return 0; }
                // TOKEN_ALL_ACCESS, SecurityImpersonation = 2, TokenPrimary = 1
                if (!Native.DuplicateTokenEx(userToken, 0xF01FF, IntPtr.Zero, 2, 1, out primary)) { error = "DuplicateTokenEx: " + new Win32Exception(Marshal.GetLastWin32Error()).Message; return 0; }
                if (!Native.CreateEnvironmentBlock(out env, primary, false)) env = IntPtr.Zero;
                var si = new Native.STARTUPINFO { cb = Marshal.SizeOf(typeof(Native.STARTUPINFO)), lpDesktop = @"winsta0\default" };
                var cmd = new StringBuilder("\"" + exe + "\" " + args);
                uint flags = Native.CREATE_UNICODE_ENVIRONMENT | Native.CREATE_NEW_PROCESS_GROUP;
                if (!Native.CreateProcessAsUser(primary, exe, cmd, IntPtr.Zero, IntPtr.Zero, false, flags, env, System.IO.Path.GetDirectoryName(exe), ref si, out var pi))
                { error = "CreateProcessAsUser: " + new Win32Exception(Marshal.GetLastWin32Error()).Message; return 0; }
                Native.CloseHandle(pi.hThread); Native.CloseHandle(pi.hProcess);
                return pi.dwProcessId;
            }
            finally
            {
                if (env != IntPtr.Zero) Native.DestroyEnvironmentBlock(env);
                if (primary != IntPtr.Zero) Native.CloseHandle(primary);
                if (userToken != IntPtr.Zero) Native.CloseHandle(userToken);
            }
        }
    }
}
