using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading.Tasks;
using ThwargLauncher.GlobalResources;

namespace ThwargLauncher
{
    /// <summary>
    /// The GameMonitor runs its own thread to read & write data to the running games
    /// It fires events to report commands & game status changes
    /// </summary>
    class GameMonitor
    {
        private readonly object _workLock = new object();

        private System.Timers.Timer _timer = new System.Timers.Timer();
        private readonly GameSessionMap _map;
        private readonly Configurator _configurator;
        private TimeSpan _liveInterval; // must be written this recently to be alive
        private TimeSpan _warningInterval; // must be written this recently to be alive
        private DateTime _lastCleanupUtc = DateTime.MinValue;
        private TimeSpan _cleanupInterval = TimeSpan.FromSeconds(15);
        private const int TIMER_SECONDS = 3;
        private const int CHARACTERFILE_CHECK_SECONDS = 30;
        private const int GAMECLIENTLOCATIONS_CHECK_SECONDS = 10;
        private DateTime _lastReadServerStatsUtc = DateTime.MinValue;
        private TimeSpan _rereadServerStatsInterval = new TimeSpan(0, 10, 0); // 10 minutes
        private DateTime _lastUpdateUi = DateTime.MinValue;
        private int _rereadRequested;
        private int _pending;
        private bool _stopped;
        public event Action CharacterFileChanged;
        private DateTime _lastCheckedCharacterFileUtc = DateTime.MinValue;
        private DateTime _characterFileTimeUtc = DateTime.MinValue;
        private DateTime _lastCheckedGameClientLocationsUtc = DateTime.MinValue;

        public enum GameChangeType { StartGame, EndGame, ChangeGame, ChangeStatus, ChangeTeam, ChangeNone };
        public delegate void GameChangeHandler(GameSession gameSession, GameChangeType changeType);
        public event GameChangeHandler GameChangeEvent;
        public delegate void GameCommandHandler(GameSession gameSession, string command);
        public event GameCommandHandler GameCommandEvent;

        public event EventHandler GameDiedEvent;
        protected void OnGameDied(EventArgs e)
        {
            if (GameDiedEvent != null)
            {
                GameDiedEvent(this, e);
            }
        }

        public GameMonitor(GameSessionMap map, Configurator configurator)
        {
            if (map == null) { throw new Exception("Null GameSessionMap in GameMonitor()"); }
            if (configurator == null) { throw new Exception("Null Configurator in GameMonitor()"); }

            _map = map;
            _configurator = configurator;
            _liveInterval = TimeSpan.FromSeconds(ConfigSettings.GetConfigInt("HeartbeatFailedTimeoutSeconds", 60));
            _warningInterval = TimeSpan.FromSeconds(ConfigSettings.GetConfigInt("HeartbeatWarningTimeoutSeconds", 15));

        }

        // Capture UI-owned settings before the monitor runs on worker threads.
        private volatile Dictionary<string, string> _accountPaths = new Dictionary<string, string>();
        private volatile Dictionary<string, string> _serverPaths = new Dictionary<string, string>();

        internal void SetClientPaths(IEnumerable<UserAccount> accounts, IEnumerable<ServerModel> servers)
        {
            var byAccount = new Dictionary<string, string>(StringComparer.Ordinal);
            var byServer = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var account in accounts)
                if (!string.IsNullOrWhiteSpace(account.CustomLaunchPath)) byAccount[account.Name] = account.CustomLaunchPath;
            foreach (var server in servers)
                if (!string.IsNullOrWhiteSpace(server.CustomLaunchPath)) byServer[server.ServerName] = server.CustomLaunchPath;
            _accountPaths = byAccount;
            _serverPaths = byServer;
        }

        private bool IsClientExecutable(string executable, ThwargFilter.HeartbeatGameStatus status)
        {
            if (string.Equals(Path.GetFileName(executable), "acclient.exe", StringComparison.OrdinalIgnoreCase))
                return true;
            string server, account;
            _serverPaths.TryGetValue(status.ServerName, out server);
            _accountPaths.TryGetValue(status.AccountName, out account);
            string effective = LaunchItem.ResolvePath(server, account, Properties.Settings.Default.ACLocation);
            return !string.IsNullOrWhiteSpace(effective) &&
                string.Equals(Path.GetFullPath(effective), executable, StringComparison.OrdinalIgnoreCase);
        }

        // The initial queue must see running clients even before the first timer tick.
        internal void DiscoverClients()
        {
            lock (_workLock)
            {
                if (_stopped) return;
                CheckExitedClients();
                var folder = new DirectoryInfo(ThwargFilter.FileLocations.GetRunningFolder());
                foreach (var file in folder.EnumerateFiles("game_*.txt"))
                {
                    int pid = ThwargFilter.FileLocations.GetProcessIdFromGameHeartbeatFilepath(file.Name);
                    if (pid > 0 && _map.GetGameSessionByProcessId(pid) == null &&
                        DateTime.UtcNow - file.LastWriteTimeUtc <= _liveInterval)
                        TryToAddGameFromHeartbeatFile(file, pid, beforeLaunch: true);
                }
            }
        }

        public void Start() // main thread
        {
            int intervalMilliseconds = 1000 * TIMER_SECONDS;
            _timer.Interval = intervalMilliseconds;
            _timer.Elapsed += _timer_Elapsed;
            _timer.Start();
            _map.CommandsReceivedEvent += MapCommandsReceivedEvent;
        }

        private void MapCommandsReceivedEvent(GameSession session)
        {
            PerformWork();
        }

        public void Stop()
        {
            _timer.Stop();
            _map.CommandsReceivedEvent -= MapCommandsReceivedEvent;
            lock (_workLock) _stopped = true;
        }

        public void QueueReread()
        {
            System.Threading.Interlocked.Exchange(ref _rereadRequested, 1);
        }

        private void _timer_Elapsed(object sender, System.Timers.ElapsedEventArgs e)
        {
            PerformWork();
        }

        // Timer and watcher callbacks share a single consumer. A change arriving
        // during a pass schedules one more pass, without losing the last wake-up.
        private void PerformWork()
        {
            if (System.Threading.Interlocked.Exchange(ref _pending, 1) != 0) return;
            lock (_workLock)
            {
                while (!_stopped && System.Threading.Interlocked.Exchange(ref _pending, 0) != 0)
                {
                    try
                    {
                        CheckExitedClients();
                        if (Globals.IsSimple) continue;
                        bool refresh = System.Threading.Interlocked.Exchange(ref _rereadRequested, 0) != 0;
                        if (refresh || DateTime.UtcNow - _lastCleanupUtc > _cleanupInterval)
                            PerformCleanupOldProcessFiles();
                        PerformReadProcessFiles(DateTime.UtcNow);
                        if (ShouldWeReadServerStats()) Task.Run((Action)PerformReadServerStats);
                        if (ShouldWeCheckCharacterFile()) PerformCheckCharacterFile();
                        if (ShouldWeCheckGameClientLocations()) PerformCheckGameClientLocations();
                        SendAndReceiveCommands();
                        UpdateUiIfNeeded();
                    }
                    catch (Exception exc) { Logger.WriteError("Game monitor: " + exc); }
                }
            }
        }

        internal void CheckExitedClients()
        {
            foreach (var session in _map.GetAllGameSessions())
            {
                if (session.Status == ServerAccountStatusEnum.Starting ||
                    session.Client == null || !session.Client.HasExited) continue;
                if (!_map.Remove(session)) continue;
                NotifyGameChange(session, GameChangeType.EndGame);
                if ((session.Confirmed || session.Recovery?.Requested == true) &&
                    !session.SuppressRelaunch && !Globals.IsSimple) OnGameDied(EventArgs.Empty);
                TryToDeleteFile(ThwargFilter.LaunchControl.GetProcessRequestPath(session.ProcessId, session.StartUtc.Ticks));
                QueueReread();
            }
        }
        private bool ShouldWeReadServerStats()
        {
            bool forceRead = false; // for debugging
            if (forceRead || _lastReadServerStatsUtc == DateTime.MinValue)
            {
                _lastReadServerStatsUtc = DateTime.UtcNow;
                return true;
            }
            TimeSpan elapsed = DateTime.UtcNow - _lastReadServerStatsUtc;
            if (elapsed > _rereadServerStatsInterval)
            {
                _lastReadServerStatsUtc = DateTime.UtcNow;
                return true;
            }
            return false;
        }
        /// <summary>
        /// Check all process files mod dates, to see if recent
        /// </summary>
        private bool ShouldWeCheckCharacterFile()
        {
            var elapsed = (DateTime.UtcNow - _lastCheckedCharacterFileUtc);
            return (elapsed.TotalSeconds > CHARACTERFILE_CHECK_SECONDS);
        }
        private void PerformCheckCharacterFile()
        {
            foreach (string filepath in ThwargFilter.FileLocations.GetAllCharacterFilePaths())
            {
                DateTime fileTimeUtc = File.GetLastWriteTimeUtc(filepath);
                if (fileTimeUtc > _characterFileTimeUtc)
                {
                    _characterFileTimeUtc = fileTimeUtc;
                    // character file changed
                    if (CharacterFileChanged != null)
                    {
                        CharacterFileChanged();
                        break; // event handler will reread them all so no need to check the rest
                    }
                }
            }
            _lastCheckedCharacterFileUtc = DateTime.UtcNow;
        }
        private bool ShouldWeCheckGameClientLocations()
        {
            var elapsed = (DateTime.UtcNow - _lastCheckedGameClientLocationsUtc);
            return (elapsed.TotalSeconds > GAMECLIENTLOCATIONS_CHECK_SECONDS);
        }
        private void PerformCheckGameClientLocations()
        {
            foreach (var session in _map.GetAllGameSessions())
            {
                if (session.Status != ServerAccountStatusEnum.Running)
                    continue;

                if (session.WindowHwnd == IntPtr.Zero)
                {
                    if (session.ProcessId != 0)
                    {
                        LookForGameWindow(session);
                    }
                    continue;
                }
                if (!session.hasRestoredWindowLocation)
                {
                    TryToRestoreSessionPlacementInfo(session);
                    session.hasRestoredWindowLocation = true;
                }
                else
                {
                    TryToSaveSessionPlacementInfo(session);
                }
            }
            _lastCheckedGameClientLocationsUtc = DateTime.UtcNow;
        }
        private void TryToRestoreSessionPlacementInfo(GameSession session)
        {
            bool restoreWindows = Properties.Settings.Default.RestoreGameWindows;
            if (!restoreWindows) { return; }
            string key = GameMonitor.GetSessionSettingsKey(Server: session.ServerName, Account: session.AccountName);
            var settings = PersistenceHelper.SettingsFactory.Get();
            string placementString = settings.GetString(key);
            IntPtr hwnd = session.WindowHwnd;
            var prevPlacement = WindowPlacementUtil.WindowPlacement.GetPlacementFromString(placementString);
            if (prevPlacement.length > 0)
            {
                var placementInfo = WindowPlacementUtil.WindowPlacement.GetPlacementInfo(hwnd);
                if (AreSameNormalSize(prevPlacement, placementInfo.Placement))
                {
                    Logger.WriteDebug("Windows are same normal size.");
                    WindowPlacementUtil.WindowPlacement.SetPlacement(hwnd, prevPlacement);
                }
                else
                {
                    Logger.WriteDebug("Windows are not the same normal size.");
                    Logger.WriteDebug("PREVPLACEMENT - Height:" + GetNormalHeight(prevPlacement) + " width:" + GetNormalWidth(prevPlacement));
                    Logger.WriteDebug("PLACEMENT - Height:" + GetNormalHeight(placementInfo.Placement) + " width:" + GetNormalWidth(placementInfo.Placement));
                }
            }
            Logger.WriteDebug("Restored game position server: {0}, account: {1}", session.ServerName, session.AccountName);

        }
        private static bool AreSameNormalSize(WindowPlacementUtil.WINDOWPLACEMENT placement1, WindowPlacementUtil.WINDOWPLACEMENT placement2)
        {
            return GetNormalHeight(placement1) == GetNormalHeight(placement2) && GetNormalWidth(placement1) == GetNormalWidth(placement2);
        }
        private static int GetNormalHeight(WindowPlacementUtil.WINDOWPLACEMENT placement) { return placement.normalPosition.Bottom - placement.normalPosition.Top; }
        private static int GetNormalWidth(WindowPlacementUtil.WINDOWPLACEMENT placement) { return placement.normalPosition.Right - placement.normalPosition.Left; }
        private void TryToSaveSessionPlacementInfo(GameSession session)
        {
            if (!Properties.Settings.Default.SaveGameWindows) { return; }
            var placementInfo = WindowPlacementUtil.WindowPlacement.GetPlacementInfo(session.WindowHwnd);
            if (placementInfo.IsEmpty())
            {
                return;
            }
            string placementString = placementInfo.PlacementString;
            if (placementString == session.WindowPlacementString)
            {
                return;
            }
            string key = GetSessionSettingsKey(session);
            var settings = PersistenceHelper.SettingsFactory.Get();
            settings.SetString(key, placementString);
            settings.Save();
            session.WindowPlacementString = placementString;
        }
        private void LookForGameWindow(GameSession session)
        {
            var finder = new ThwargUtils.WindowFinder();
            IntPtr hwnd = finder.FindWindowByCaptionAndProcessId(regex: null, newWindow: false, processId: session.ProcessId);
            if (hwnd != (IntPtr)0)
            {
                // Only save hwnd if window has been renamed, meaning launch completed
                string gameCaptionPattern = ConfigSettings.GetConfigString("GameCaptionPattern", null);
                string caption = ThwargUtils.WindowFinder.GetWindowTextString(hwnd);
                if (caption != gameCaptionPattern)
                {
                    session.WindowHwnd = hwnd;
                }
            }

        }
        private string GetSessionSettingsKey(GameSession session)
        {
            return GetSessionSettingsKey(session.ServerName, session.AccountName);
        }
        public static string GetSessionSettingsKey(string Server, string Account)
        {
            return string.Format("s:{0}-a:{1}", Server, Account);
        }
        private void SendAndReceiveCommands()
        {
            var writer = new ThwargFilter.Channels.ChannelWriter();
            foreach (var session in _map.GetAllGameSessions())
            {
                var channel = session.GameChannel;
                if (channel == null || session.Client.HasExited) continue;
                try
                {
                    if (channel.NeedsToWrite) writer.WriteCommandsToFile(channel);
                }
                catch (Exception exc) { Logger.WriteError("Command write will retry: " + exc.Message); }
                try { writer.ReadCommandsFromFile(channel); }
                catch (Exception exc) { Logger.WriteError("Command read failed: " + exc.Message); }

                ThwargFilter.Channels.Command cmd;
                while ((cmd = channel.DequeueInbound()) != null)
                {
                    if (string.IsNullOrWhiteSpace(cmd.CommandString)) continue;
                    try { NotifyGameCommand(session, cmd.CommandString); }
                    catch (Exception exc) { Logger.WriteError("Command processing failed: " + exc.Message); }
                }
            }
        }
        private void UpdateUiIfNeeded()
        {
            if (_lastUpdateUi != DateTime.MinValue && DateTime.UtcNow - _lastUpdateUi < TimeSpan.FromSeconds(20))
            {
                return;
            }
            // periodic update to UI to get account summaries changing
            foreach (var session in _map.GetAllGameSessions())
            {
                if (session.GameChannel != null)
                {
                    NotifyGameChange(session, GameChangeType.ChangeNone);
                }
            }
            _lastUpdateUi = DateTime.UtcNow;
        }
        /// <summary>
        /// Read all process files
        ///  Check if any characters have changed
        /// </summary>
        internal static bool MatchesInstance(ThwargFilter.HeartbeatGameStatus status, int pid,
            DateTime startUtc, DateTime writtenUtc)
        {
            if (status.ProcessId != pid || pid <= 0 || writtenUtc < startUtc) return false;
            if (status.ProcessStartUtcTicks != 0) return status.ProcessStartUtcTicks == startUtc.Ticks;
            // 1.4 and older filters only give the uptime rounded down to seconds.
            return status.UptimeSeconds >= 0 &&
                Math.Abs((writtenUtc - startUtc).TotalSeconds - status.UptimeSeconds) < 3;
        }

        internal void PerformReadProcessFiles(DateTime nowUtc)
        {
            foreach (var session in _map.GetAllGameSessions())
            {
                if (session.Client == null || session.Client.HasExited) continue;
                try
                {
                    string filepath = session.ProcessStatusFilepath;
                    DateTime writtenUtc = File.GetLastWriteTimeUtc(filepath);
                    var age = nowUtc - writtenUtc;
                    if (age > _liveInterval)
                    {
                        // A missing or stalled filter is not evidence of process exit.
                        if (session.Status == ServerAccountStatusEnum.Running)
                        {
                            session.Status = ServerAccountStatusEnum.Warning;
                            NotifyGameChange(session, GameChangeType.ChangeStatus);
                        }
                        session.Recovery?.TryRecover(session, _map, nowUtc, writtenUtc, null);
                        continue;
                    }
                    var response = ThwargFilter.LaunchControl.GetHeartbeatStatus(filepath);
                    var status = response.Status;
                    if (!response.IsValid || !MatchesInstance(status, session.ProcessId, session.StartUtc, writtenUtc)
                        || !string.Equals(session.AccountName, status.AccountName, StringComparison.Ordinal)
                        || !string.Equals(session.ServerName, status.ServerName, StringComparison.Ordinal))
                    {
                        session.Recovery?.Reset();
                        continue;
                    }
                    if (session.Recovery?.TryRecover(session, _map, nowUtc, writtenUtc, status) == true) continue;
                    if (session.LastGoodStatusUtc == writtenUtc && session.Status == ServerAccountStatusEnum.Running
                        && age < _warningInterval) continue;

                    bool first = session.GameChannel == null;
                    _map.StartSessionWatcher(session);
                    var previous = session.Status;
                    if (previous != ServerAccountStatusEnum.Starting)
                        session.Status = age < _warningInterval ? ServerAccountStatusEnum.Running : ServerAccountStatusEnum.Warning;
                    if (status.IsOnline && session.Status == ServerAccountStatusEnum.Running) session.Confirmed = true;
                    session.LastGoodStatusUtc = writtenUtc;
                    session.UptimeSeconds = status.UptimeSeconds;
                    string character = status.ActualCharacterName ?? status.CharacterName;
                    if (character == "LoginNotComplete") character = null;
                    bool changed = session.CharacterName != character;
                    session.CharacterName = character;
                    bool teamChanged = session.TeamList != status.TeamList;
                    if (teamChanged) session.AssignTeamSetFromString(status.TeamList);
                    if (first)
                    {
                        NotifyGameChange(session, GameChangeType.StartGame);
                        if (!_configurator.ContainsThwargFilterPath(status.ThwargFilterFilePath))
                            _configurator.AddGameConfig(new Configurator.GameConfig
                            {
                                ThwargFilterPath = status.ThwargFilterFilePath,
                                ThwargFilterVersion = status.ThwargFilterVersion
                            });
                    }
                    else if (changed) NotifyGameChange(session, GameChangeType.ChangeGame);
                    else if (previous != session.Status) NotifyGameChange(session, GameChangeType.ChangeStatus);
                    if (teamChanged) NotifyGameChange(session, GameChangeType.ChangeTeam);
                }
                catch (Exception exc)
                {
                    session.Recovery?.Reset();
                    Logger.WriteError("Reading game status: " + exc.Message);
                }
            }
        }

        class ServerPlayerCount
        {
            public string Server { get; set; }
            public int Count { get; set; }
            public string Age { get; set; }
        }
        private void PerformReadServerStats()
        {
            try
            {
                string url = Properties.Settings.Default.ServerCountUrl;
                using (var wc = new WebClient())
                {
                    string datastr = wc.DownloadString(url);
                    foreach (var data in JsonConvert.DeserializeObject<List<ServerPlayerCount>>(datastr))
                    {
                        System.Windows.Application.Current.Dispatcher.BeginInvoke(new Action(() =>
                            ServerManager.UpdatePlayerCount(data.Server, data.Count, data.Age)));
                    }
                }
            }
            catch (Exception exc)
            {
                Logger.WriteDebug("Player count unavailable: " + exc.Message);
            }
        }
        private void PerformCleanupOldProcessFiles()
        {
            var dir = new DirectoryInfo(ThwargFilter.FileLocations.GetRunningFolder());
            foreach (var file in dir.EnumerateFiles("game_*.txt"))
            {
                int pid = ThwargFilter.FileLocations.GetProcessIdFromGameHeartbeatFilepath(file.Name);
                if (pid <= 0 || _map.GetGameSessionByProcessId(pid) != null) continue;
                if (DateTime.UtcNow - file.LastWriteTimeUtc > _liveInterval)
                {
                    TryToDeleteFile(file.FullName);
                    continue;
                }
                TryToAddGameFromHeartbeatFile(file, pid);
            }
            foreach (var pattern in new[] { "incmds_*.txt", "outcmds_*.txt", "incmds_*.receipt", "outcmds_*.receipt" })
            {
                foreach (var file in dir.EnumerateFiles(pattern))
                {
                    int pid;
                    if (DateTime.UtcNow - file.LastWriteTimeUtc > _liveInterval &&
                        int.TryParse(Path.GetFileNameWithoutExtension(file.Name).Split('_').Last(), out pid) &&
                        _map.GetGameSessionByProcessId(pid) == null)
                        TryToDeleteFile(file.FullName);
                }
            }
            _lastCleanupUtc = DateTime.UtcNow;
        }

        private void TryToAddGameFromHeartbeatFile(FileInfo file, int pid, bool beforeLaunch = false)
        {
            var response = ThwargFilter.LaunchControl.GetHeartbeatStatus(file.FullName);
            // Older filters exclusively lock the file during each heartbeat.
            if (beforeLaunch && !response.IsValid)
            {
                System.Threading.Thread.Sleep(20);
                file.Refresh();
                if (!file.Exists) return;
                response = ThwargFilter.LaunchControl.GetHeartbeatStatus(file.FullName);
            }
            var status = response.Status;
            if (!response.IsValid || status.ProcessId != pid || string.IsNullOrEmpty(status.AccountName)
                || string.IsNullOrEmpty(status.ServerName)) return;
            Process process = null;
            try
            {
                process = Process.GetProcessById(pid);
                var handle = process.Handle;
                if (process.HasExited ||
                    !MatchesInstance(status, pid, process.StartTime.ToUniversalTime(), file.LastWriteTimeUtc)) return;
                if (!IsClientExecutable(process.MainModule.FileName, status)) return;
                var session = _map.StartLaunchingSession(status.ServerName, status.AccountName);
                if (session == null) return;
                try
                {
                    _map.BindProcess(session, process);
                    process = null; // The session now owns this handle.
                    session.Confirmed = status.IsOnline;
                }
                finally { _map.EndLaunchingSession(session); }
            }
            catch (ArgumentException) { } // Client has already exited.
            catch (Exception exc) { Logger.WriteError("Cannot identify game client: " + exc.Message); }
            finally { process?.Dispose(); }
        }
        private void TryToDeleteFile(string filepath)
        {
            for (int i = 0; i < 5; ++i)
            {
                try
                {
                    File.Delete(filepath);
                    return;
                }
                catch
                {
                }
                System.Threading.Thread.Sleep(100);
            }
        }
        /// <summary>
        /// Remove all game sessions
        /// This is used to stop all the file watches
        /// </summary>
        public void RemoveAllSessions()
        {
            foreach (var session in _map.GetAllGameSessions()) _map.Remove(session);
        }
        private void NotifyGameChange(GameSession gameSession, GameChangeType changeType)
        {
            if (GameChangeEvent != null)
            {
                GameChangeEvent(gameSession, changeType);
            }
        }
        private void NotifyGameCommand(GameSession gameSession, string command)
        {
            if (GameCommandEvent != null)
            {
                GameCommandEvent(gameSession, command);
            }
        }
        public void KillSessionAndNotify(GameSession inboundGameSession)
        {
            var pid = inboundGameSession.ProcessId;
            try
            {
                if (!Globals.NeverKillClients && inboundGameSession.Client != null &&
                    _map.GetGameSessionByProcessId(pid) == inboundGameSession && !inboundGameSession.Client.HasExited)
                {
                    inboundGameSession.SuppressRelaunch = true;
                    inboundGameSession.Client.Kill();
                }
            }
            catch (Exception exc)
            {
                Logger.WriteError("Exception killing session pid {0}: {1}", pid, exc);
            }

        }
        public void KillAllSessionsAndNotify()
        {
            foreach (var session in _map.GetAllGameSessions())
            {
                KillSessionAndNotify(session);
            }
        }
        public void DisableWindowPosition(GameSession inboundGameSession)
        {
            Properties.Settings.Default.SaveGameWindows = false;
            Properties.Settings.Default.RestoreGameWindows = false;
            Properties.Settings.Default.Save();
        }
        public void LockWindowPosition(GameSession inboundGameSession)
        {
            TryToSaveSessionPlacementInfo(inboundGameSession);
            Properties.Settings.Default.SaveGameWindows = false;
            Properties.Settings.Default.RestoreGameWindows = true;
            Properties.Settings.Default.Save();
        }
        public void UnlockWindowPosition(GameSession inboundGameSession)
        {
            Properties.Settings.Default.SaveGameWindows = true;
            Properties.Settings.Default.RestoreGameWindows = true;
            Properties.Settings.Default.Save();
        }
    }
}
