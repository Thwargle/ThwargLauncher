using System;
using System.Collections.Generic;
using System.Configuration;
using System.Linq;
using System.Windows;
using System.Text;
using System.Threading.Tasks;

namespace ThwargLauncher
{
    /// <summary>
    /// This object launches the disparate systems and wires them up
    /// </summary>
    class AppCoordinator
    {
        private static AppCoordinator theAppCoordinator = null;
        private AccountManager _accountManager = null;
        private MainWindow _mainWindow;
        private MainWindowViewModel _mainViewModel;
        private WebService.WebServiceManager _webManager = new WebService.WebServiceManager();
        private GameSessionMap _gameSessionMap;
        private Configurator _configurator;
        private GameMonitor _gameMonitor;
        private UiGameMonitorBridge _uiGameMonitorBridge = null;
        private LogWriter _logWriter = null;
        private CommandManager _commandManager = null;
        private ServerMonitor _monitor = null;
        private bool? _autoLaunchOnStart;

        public AppCoordinator()
        {
            theAppCoordinator = this;

            ConfigureLogger();

            if (!MigrateSettingsIfNeeded())
            {
                Application.Current.Shutdown(1);
                return;
            }

            UpdateService.CleanCache();
            ParseCommandLine();

            var dwMode = UtilityCode.WinSetErrorMode.SetErrorMode(UtilityCode.WinSetErrorMode.ErrorModes.SEM_NOGPFAULTERRORBOX);
            UtilityCode.WinSetErrorMode.SetErrorMode(dwMode | UtilityCode.WinSetErrorMode.ErrorModes.SEM_NOGPFAULTERRORBOX);

            BeginMonitoringGame();

            ShowMainWindow();

            BeginMonitoringServers();
            Application.Current.Dispatcher.BeginInvoke(new Action(() =>
            {
                var owner = Application.Current.Windows.OfType<SimpleLaunchWindow>().FirstOrDefault(w => w.IsVisible)
                    ?? (Window)_mainWindow;
                _ = LogCleanupWindow.OfferAsync(owner, manual: false);
            }));
            if (!Properties.Settings.Default.SkipAutoUpdate)
                Application.Current.Dispatcher.BeginInvoke(new Action(() => UpdateWindow.Check(false)));
        }
        private bool MigrateSettingsIfNeeded()
        {
            try
            {
                UpgradeSettings(Properties.Settings.Default);
                return true;
            }
            catch (Exception exc)
            {
                Logger.WriteError("Failed to upgrade settings: " + exc);
                MessageBox.Show("Your previous settings could not be loaded. Your configuration files were kept. " +
                    "Check the launcher log and try again.", "Settings error", MessageBoxButton.OK, MessageBoxImage.Error);
                return false;
            }
        }
        internal static void UpgradeSettings(Properties.Settings settings)
        {
            bool upgrade = settings.NeedsUpgrade;
            string legacy = settings.SimpleLaunch_Password;
            if (upgrade)
            {
                // Upgrade() can write user.config before returning. Exclude the plaintext
                // field and completion flag from the provider's automatic copy.
                legacy = settings.GetPreviousVersion(nameof(settings.SimpleLaunch_Password)) as string ?? legacy;
                foreach (var name in new[] { nameof(settings.SimpleLaunch_Password), nameof(settings.NeedsUpgrade) })
                    settings.Properties[name].Attributes[typeof(NoSettingsVersionUpgradeAttribute)] =
                        new NoSettingsVersionUpgradeAttribute();

                settings.Upgrade();
                PersistenceHelper.SettingsFactory.Get().SetString("AddServerPlacement", null);
            }
            if (!upgrade && string.IsNullOrEmpty(legacy)) return;

            // Never replace an existing protected value with an older password.
            if (!string.IsNullOrEmpty(legacy) && string.IsNullOrEmpty(settings.SimpleLaunch_WindowsPassword))
                settings.SimpleLaunch_WindowsPassword = SavedPassword.Protect(legacy);
            settings.SimpleLaunch_Password = "";
            settings.NeedsUpgrade = false;
            settings.Save();
        }

        private void ParseCommandLine()
        {
            try
            {
                var switches = new CSharpCLI.Argument.SwitchCollection();
                switches.Add(new CSharpCLI.Argument.Switch("Profile", numberArguments: 1, isRequired: false));
                switches.Add(new CSharpCLI.Argument.Switch("AutoRelaunch", hasArguments: true, isRequired: false));
                switches.Add(new CSharpCLI.Argument.Switch("NeverKillClients", hasArguments: true, isRequired: false));
                switches.Add(new CSharpCLI.Argument.Switch("AutoLaunchOnStart", hasArguments: true, isRequired: false));
                var args = System.Environment.GetCommandLineArgs();
                var parser = new CSharpCLI.Parse.ArgumentParser(args, switches);
                parser.Parse();
                if (parser.IsParsed("Profile"))
                {
                    string profileName = parser.GetValue("Profile");
                    Properties.Settings.Default.LastProfileName = profileName;
                    Properties.Settings.Default.Save();
                }
                if (parser.IsParsed("AutoRelaunch"))
                {
                    bool parsedValue = true;
                    var setting = parser.GetValues("AutoRelaunch");
                    if (setting.Length > 0)
                    {
                        string value = parser.GetValue("AutoRelaunch", 1);
                        parsedValue = PersistenceHelper.AppSettings.ObjToBool(value, true);
                    }
                    Properties.Settings.Default.AutoRelaunch = parsedValue;
                    Properties.Settings.Default.Save();
                }
                if (parser.IsParsed("NeverKillClients"))
                {
                    bool parsedValue = true;
                    var setting = parser.GetValues("NeverKillClients");
                    if (setting.Length > 0)
                    {
                        string value = parser.GetValue("NeverKillClients", 1);
                        parsedValue = PersistenceHelper.AppSettings.ObjToBool(value, true);
                    }
                    Properties.Settings.Default.NeverKillClients = parsedValue;
                    Properties.Settings.Default.Save();
                }
                if (parser.IsParsed("AutoLaunchOnStart"))
                {
                    var values = parser.GetValues("AutoLaunchOnStart");
                    _autoLaunchOnStart = values.Length == 0 ||
                        PersistenceHelper.AppSettings.ObjToBool(values[0], false);
                }
            }
            catch (Exception exc)
            {
                throw new Exception("Error reading command line arguments", exc);
            }
        }
        /// <summary>
        /// Launch thread to monitor game files
        /// </summary>
        private void BeginMonitoringGame()
        {
            _configurator = new Configurator();
            RecordGameDll();
            _gameSessionMap = new GameSessionMap();
            _gameMonitor = new GameMonitor(_gameSessionMap, _configurator);
            _accountManager = new AccountManager(_gameMonitor);
            _mainViewModel = new MainWindowViewModel(_accountManager, _gameSessionMap, _configurator);
            _mainViewModel.RequestShowMainWindowEvent += () => _mainWindow.Show();
            _commandManager = new CommandManager(_gameMonitor, _gameSessionMap);
            bool testCommandTokenParser = true;
            if (testCommandTokenParser)
            {
                _commandManager.TestParse();
            }
            _uiGameMonitorBridge = new UiGameMonitorBridge(_gameMonitor, _mainViewModel);
            _uiGameMonitorBridge.Start();
            _gameMonitor.Start();
        }

        private void ConfigureLogger()
        {
            // Logger is a static object, so it already exists
            string logfilepath = GetLauncherLogPath();
            _logWriter = new LogWriter(logfilepath);
        }
        private void BeginMonitoringServers()
        {
            if (TryGetServerMonitorEnabled())
            {
                _monitor = new ServerMonitor();
                _monitor.StartMonitor(() => { return ServerManager.ServerList; });
            }
        }
        private bool TryGetServerMonitorEnabled()
        {
            try
            {
                return Properties.Settings.Default.ServerMonitorEnabled;
            }
            catch
            {
                return true;
            }
        }
        private void ShowMainWindow()
        {
            _mainWindow = new MainWindow(_mainViewModel, _gameSessionMap, _gameMonitor, _autoLaunchOnStart);
            _mainWindow.Closing += mainWindow_Closing;
            _mainWindow.Show();
            if (TryGetLastUsedSimpleLaunch())
            {
                _mainViewModel.DisplaySimpleLauncher();
            }
        }
        private bool TryGetLastUsedSimpleLaunch()
        {
            try
            {
                return Properties.Settings.Default.LastUsedSimpleLaunch;
            }
            catch
            {
                return true;
            }
        }
        internal string GetLauncherLogPath()
        {
            string filepath = System.IO.Path.Combine(ThwargFilter.FileLocations.AppLogsFolder, "ThwargLauncher-%PID%_log.txt");
            filepath = ThwargFilter.FileLocations.ExpandFilepath(filepath);
            ThwargFilter.FileLocations.CreateAnyNeededFoldersOfFile(filepath);
            return filepath;
        }
        private void RecordGameDll()
        {
            var info = ThwargFilter.LaunchControl.GetThwargFilterInfo();
            _configurator.AddGameConfig(
                new Configurator.GameConfig()
                {
                    ThwargFilterPath = info.ThwargFilterPath,
                    ThwargFilterVersion = info.ThwargFilterVersion
                }
                );
        }
        internal static bool ReadyForUpdate()
        {
            var app = theAppCoordinator;
            if (app._stopping || app._mainWindow.LaunchInProgress ||
                app._gameSessionMap.HasSessions)
                return false;
            var games = System.Diagnostics.Process.GetProcessesByName("acclient");
            foreach (var game in games) game.Dispose();
            return games.Length == 0 && !Application.Current.Windows.Cast<Window>().Any(w =>
                w.IsVisible && !(w is MainWindow || w is HelpWindow || w is SimpleLaunchWindow || w is UpdateWindow));
        }

        internal static async Task CloseForUpdate()
        {
            var app = theAppCoordinator;
            var simple = Application.Current.Windows.OfType<SimpleLaunchWindow>().FirstOrDefault(w => w.IsVisible);

            // Do every fallible save on the UI thread before disabling the views or
            // stopping their workers. A failed save leaves the editor open for retry.
            simple?.SaveForUpdate();
            app._mainWindow.SaveWindow(true);
            app._mainViewModel.ShutSubsidiaryWindows();
            if (!ReadyForUpdate()) throw new InvalidOperationException("Close game clients and editors before updating.");

            app._stopping = true;
            app._mainWindow.StopForUpdate();
            if (simple != null) simple.IsEnabled = false;
            await app.StopMonitoringAsync();
            app._stopped = true;
            // Closing Simple View also closes its owner through OnSimpleLaunchWindowClosing.
            if (simple != null) simple.CloseAfterSave();
            else app._mainWindow.Close();
            if (Application.Current.Windows.Cast<Window>().Any(w => w == simple || w == app._mainWindow))
                throw new OperationCanceledException("The launcher could not close.");
        }

        private bool _stopping;
        private bool _stopped;
        async void mainWindow_Closing(object sender, System.ComponentModel.CancelEventArgs e)
        {
            if (e.Cancel || _stopped) return;
            e.Cancel = true;
            if (_stopping) return;
            _stopping = true;
            foreach (var window in Application.Current.Windows.OfType<UpdateWindow>().ToArray()) window.Close();
            _mainWindow.IsEnabled = false;
            _mainViewModel.ShutSubsidiaryWindows();
            await StopMonitoringAsync();
            // Defer Close even when StopMonitor completed synchronously.
            _stopped = true;
            _ = _mainWindow.Dispatcher.BeginInvoke(new Action(_mainWindow.Close));
        }

        private async Task StopMonitoringAsync()
        {
            EndMonitoringGame();
            try
            {
                if (_monitor != null) await _monitor.StopMonitor();
            }
            catch (Exception exc) { Logger.WriteError("Stopping server monitor: " + exc.Message); }
        }
        private void EndMonitoringGame()
        {
            _uiGameMonitorBridge.Stop();
            _gameMonitor.Stop();
            _commandManager.StopHandling();
            _gameMonitor.RemoveAllSessions();
        }
        public static GameSession GetTheGameSessionByServerAccount(string serverName, string accountName)
        {
            // architectural problem getting to the game session map
            return theAppCoordinator._gameSessionMap.GetGameSessionByServerAccount(serverName: serverName, accountName: accountName);
        }
    }
}
