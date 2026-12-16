using System;
using System.Diagnostics;
using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;
using System.ServiceProcess;
using AVDSaPM.Core;

namespace AVDSaPM.Service
{
    /// <summary>--install / --uninstall (administrator). Uses sc.exe so there is no installer dependency.</summary>
    public static class Installer
    {
        public static string InstallDir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "AVDSaPM");

        public static int Install(string share, Action<string> say)
        {
            if (!IsAdmin()) { say("--install requires an elevated (administrator) prompt."); return 5; }
            Directory.CreateDirectory(InstallDir);
            string src = Config.ExePath, dst = Path.Combine(InstallDir, Path.GetFileName(src));
            StopIfRunning(say);
            if (!string.Equals(Path.GetFullPath(src), Path.GetFullPath(dst), StringComparison.OrdinalIgnoreCase))
            {
                StopInstalledAgents(dst, say);   // upgrade: session agents lock the installed exe; the service relaunches them
                File.Copy(src, dst, true);
                var ini = Path.Combine(Config.ExeDir, Config.FileName);
                var dstIni = Path.Combine(InstallDir, Config.FileName);
                if (File.Exists(ini) && !File.Exists(dstIni)) File.Copy(ini, dstIni);
                say("Copied to " + dst);
            }
            if (!string.IsNullOrWhiteSpace(share)) WriteIniValue(Path.Combine(InstallDir, Config.FileName), "SharePath", share, say);

            // Shared state/data folder writable by every session's agent.
            Directory.CreateDirectory(Config.StateDir);
            Directory.CreateDirectory(Path.Combine(Config.ProgramDataDir, "data"));
            try
            {
                var ds = Directory.GetAccessControl(Config.ProgramDataDir);
                ds.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null), FileSystemRights.Modify,
                    InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
                Directory.SetAccessControl(Config.ProgramDataDir, ds);
            }
            catch (Exception ex) { say("Warning: could not set ACL on " + Config.ProgramDataDir + ": " + ex.Message); }

            bool exists = ServiceExists();
            string bin = "\"" + dst + "\" --service";
            if (!exists) Sc($"create {MonitorService.Name} binPath= \"{bin.Replace("\"", "\\\"")}\" start= auto DisplayName= \"AVD Stability and Performance Monitor\"", say);
            else Sc($"config {MonitorService.Name} binPath= \"{bin.Replace("\"", "\\\"")}\" start= auto", say);
            Sc($"description {MonitorService.Name} \"Collects AVD, FSLogix, logon and resource-leak diagnostics. https://github.com/lesingerd/AVDSaPM\"", say);
            Sc($"failure {MonitorService.Name} reset= 86400 actions= restart/10000/restart/30000/restart/60000", say);
            Sc($"failureflag {MonitorService.Name} 1", say);
            Sc($"sidtype {MonitorService.Name} unrestricted", say);
            try { if (!EventLog.SourceExists("AVDSaPM")) EventLog.CreateEventSource("AVDSaPM", "Application"); } catch { }
            Sc($"start {MonitorService.Name}", say);
            say("Installed. The service starts automatically, traces every logon and launches the tray agent in each user session.");
            return 0;
        }

        public static int Uninstall(Action<string> say)
        {
            if (!IsAdmin()) { say("--uninstall requires an elevated (administrator) prompt."); return 5; }
            StopIfRunning(say);
            if (ServiceExists()) Sc($"delete {MonitorService.Name}", say);
            foreach (var p in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(Config.ExePath)))
            {
                try { if (p.Id != Process.GetCurrentProcess().Id) p.Kill(); } catch { }
            }
            say("Service removed. Data in " + Config.ProgramDataDir + " and " + InstallDir + " was left in place.");
            return 0;
        }

        private static void StopInstalledAgents(string installedExe, Action<string> say)
        {
            int n = 0;
            foreach (var p in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(installedExe)))
            {
                try
                {
                    if (p.Id == Process.GetCurrentProcess().Id) continue;
                    if (!string.Equals(p.MainModule?.FileName, installedExe, StringComparison.OrdinalIgnoreCase)) continue;
                    p.Kill(); p.WaitForExit(10000); n++;
                }
                catch { }
                finally { p.Dispose(); }
            }
            if (n > 0) say($"Stopped {n} running agent(s) of the previous version; the service restarts them.");
        }

        private static void StopIfRunning(Action<string> say)
        {
            try
            {
                using (var sc = new ServiceController(MonitorService.Name))
                {
                    if (sc.Status != ServiceControllerStatus.Stopped)
                    {
                        sc.Stop();
                        sc.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(30));
                        say("Service stopped.");
                    }
                }
            }
            catch { }
        }

        private static bool ServiceExists()
        {
            try { using (var sc = new ServiceController(MonitorService.Name)) { var _ = sc.Status; return true; } }
            catch { return false; }
        }

        private static void Sc(string args, Action<string> say)
        {
            var psi = new ProcessStartInfo("sc.exe", args) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
            using (var p = Process.Start(psi))
            {
                string o = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
                p.WaitForExit(30000);
                say($"sc {args.Split(' ')[0]}: exit {p.ExitCode}" + (p.ExitCode != 0 ? " " + o.Trim() : ""));
            }
        }

        public static void WriteIniValue(string path, string key, string value, Action<string> say)
        {
            try
            {
                var lines = File.Exists(path) ? new System.Collections.Generic.List<string>(File.ReadAllLines(path)) : Config.NewFileHeader();
                bool found = false;
                for (int i = 0; i < lines.Count; i++)
                    if (lines[i].TrimStart().StartsWith(key + "=", StringComparison.OrdinalIgnoreCase)) { lines[i] = key + "=" + value; found = true; }
                if (!found) lines.Add(key + "=" + value);
                File.WriteAllLines(path, lines);
                say($"{key} saved to {path}");
            }
            catch (Exception ex) { say("Could not write " + path + ": " + ex.Message); }
        }

        public static bool IsAdmin()
        {
            using (var id = WindowsIdentity.GetCurrent()) return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
        }
    }
}
