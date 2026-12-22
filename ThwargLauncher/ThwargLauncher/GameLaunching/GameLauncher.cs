using System;
using System.Diagnostics;
using System.IO;
using ThwargFilter;
using System.Runtime.InteropServices;
using ThwargLauncher.GlobalResources;

namespace ThwargLauncher
{
    public class GameLaunchResult
    {
        public bool Success;
        public int ProcessId;
        public string ServerNameReported;
    }

    public delegate bool ShouldStopLaunching(object sender, EventArgs e);
    /// <summary>
    /// Called by Launch Manager to actually fire off a process for one game
    /// Called on worker thread
    /// </summary>
    class GameLauncher
    {
        [DllImport("injector.dll", CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
        public static extern int LaunchInjected(string command_line, string working_directory, string inject_dll_path, [MarshalAs(UnmanagedType.LPStr)] string initialize_function);

        public event ShouldStopLaunching StopLaunchEvent;

        public delegate void ReportGameStatusHandler(GameStatusNotice statusNotice);
        public event ReportGameStatusHandler ReportGameStatusEvent;
        private void ReportGameStatusWaiting(string status)
        {
            if (ReportGameStatusEvent == null) { return; }
            var statusNotice = GameStatusNotice.CreateWaiting(status);
            ReportGameStatusEvent(statusNotice);
        }

        private bool CheckForStop()
        {
            if (StopLaunchEvent != null)
            {
                return StopLaunchEvent(this, null);
            }
            else
            {
                return false;
            }
        }

        public event Action<Process> ProcessStarted;

        internal static ProcessStartInfo BuildStartInfo(string path, LaunchItem item)
        {
            if (!File.Exists(path)) throw new FileNotFoundException("Missing game client: " + path);
            if (string.IsNullOrWhiteSpace(item.ServerName) || string.IsNullOrWhiteSpace(item.AccountName))
                throw new ArgumentException("A server and account are required.");

            return new ProcessStartInfo
            {
                FileName = path,
                Arguments = ClientArguments.Build(item.EMU, item.IpAndPort, item.AccountName, item.Password, item.RodatSetting),
                WorkingDirectory = Path.GetDirectoryName(path),
                CreateNoWindow = true,
                UseShellExecute = false
            };
        }

        public GameLaunchResult LaunchGameClient(string path, LaunchItem item, Func<bool> killOnCancel)
        {
            var start = BuildStartInfo(path, item);
            var result = new GameLaunchResult();
            var startedUtc = DateTime.UtcNow;
            var elapsed = Stopwatch.StartNew();
            LaunchControl.RecordLaunchInfo(item.ServerName, item.AccountName, item.CharacterSelected, startedUtc);
            if (CheckForStop()) return result;

            Process client;
            if (ShouldWeUseDecal(item.IsSimpleLaunch))
            {
                int pid = LaunchInjected(ClientArguments.Quote(path) + " " + start.Arguments,
                    start.WorkingDirectory, DecalInjection.GetDecalLocation(), "DecalStartup");
                if (pid <= 0) throw new InvalidOperationException("Decal could not start the game client.");
                client = Process.GetProcessById(pid);
            }
            else client = Process.Start(start);

            if (client == null) throw new InvalidOperationException("No game process was started.");
            ProcessStarted(client);
            result.ProcessId = client.Id;
            LaunchControl.RecordProcessLaunchInfo(client.Id, client.StartTime.ToUniversalTime().Ticks,
                item.ServerName, item.AccountName, item.CharacterSelected, startedUtc);
            if (item.IsSimpleLaunch)
            {
                result.Success = true;
                return result;
            }

            int seconds = Math.Max(1, ConfigSettings.GetConfigInt("LauncherGameTimeoutSeconds", 120));
            var response = WaitForLogin(client, item, startedUtc, elapsed, TimeSpan.FromSeconds(seconds));
            if (response != null)
            {
                result.ServerNameReported = response.ServerNameReported;
                if (!string.Equals(item.ServerName, response.ServerNameReported, StringComparison.OrdinalIgnoreCase))
                    Logger.WriteInfo("Server '{0}' reported its name as '{1}'.", item.ServerName, response.ServerNameReported);
                result.Success = true;
            }
            else if (CheckForStop())
            {
                if (killOnCancel() && !Globals.NeverKillClients && !client.HasExited) client.Kill();
            }
            else if (!client.HasExited)
            {
                // A missing response (including an older filter using the advertised
                // server name) does not prove failure. Keep tracking this process.
                Logger.WriteInfo("No login confirmation for PID {0} within {1}s. Client left running.", client.Id, seconds);
                ReportGameStatusWaiting("No login confirmation. Client left running.");
            }
            return result;
        }

        internal LaunchControl.LaunchResponse WaitForLogin(Process client, LaunchItem item,
            DateTime startedUtc, Stopwatch elapsed, TimeSpan timeout)
        {
            var path = FileLocations.GetCharacterFilePath(item.ServerName, item.AccountName);
            var delay = TimeSpan.FromSeconds(Math.Max(0, ConfigSettings.GetConfigInt("LauncherGameLoginTime", 0)));
            TimeSpan? readyAt = null;
            LaunchControl.LaunchResponse response = null;
            while (elapsed.Elapsed < timeout && !CheckForStop() && !client.HasExited)
            {
                if (response == null)
                {
                    var candidate = LaunchControl.GetLaunchResponse(item.ServerName, item.AccountName, DateTime.UtcNow - startedUtc);
                    if (candidate.IsValid && candidate.ProcessId == client.Id &&
                        candidate.ResponseTime.ToUniversalTime() >= startedUtc)
                        response = candidate;
                }
                if (response != null && !readyAt.HasValue && File.GetLastWriteTimeUtc(path) >= startedUtc)
                    readyAt = elapsed.Elapsed + delay;
                if (readyAt.HasValue && elapsed.Elapsed >= readyAt.Value) return response;
                ReportGameStatusWaiting(string.Format("Waiting for game: {0}/{1} sec",
                    (int)elapsed.Elapsed.TotalSeconds, timeout.TotalSeconds));
                if (client.WaitForExit(200)) break;
            }
            return null;
        }

        private static bool ShouldWeUseDecal(bool simpleLaunch)
        {
            if (!DecalInjection.IsDecalInstalled())
            {
                // decal not installed, so we obviously don't want to try to use it
                return false;
            }
            if (simpleLaunch)
            {
                // use decal if the user chose the checkbox to use it
                return Properties.Settings.Default.InjectDecal;
            }
            else
            { // advanced mode always uses decal if possible
                return true;
            }
        }
    }
}
