using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Navigation;
using ThwargLauncher.AccountManagement;

namespace ThwargLauncher
{
    /// <summary>
    /// Interaction logic for MainWindow.xaml
    /// </summary>
    public partial class MainWindow : Window
    {
        //private Dictionary<string, List<AccountCharacter>> _allAccountCharacters;

        private List<string> _Images = new List<string>();
        private Random _rand = new Random();
        private BackgroundWorker _worker = new BackgroundWorker();
        private string _clientExeLocation;

        private bool _autoLaunchOnStart;

        private readonly MainWindowViewModel _viewModel;
        private readonly GameSessionMap _gameSessionMap;
        private readonly GameMonitor _gameMonitor;
        private readonly LaunchWorker _launchWorker;

        readonly SynchronizationContext _uicontext;
        private System.Timers.Timer _timer;

        public static string OldUsersFilePath = Path.Combine(Configuration.AppFolder, "UserNames.txt");

        private System.Collections.Concurrent.ConcurrentQueue<LaunchItem> _launchConcurrentQueue =
            new System.Collections.Concurrent.ConcurrentQueue<LaunchItem>();

        internal MainWindow(MainWindowViewModel mainWindowViewModel, GameSessionMap gameSessionMap, GameMonitor gameMonitor, bool? autoLaunchOnStart = null)
        {
            if (mainWindowViewModel == null) { throw new Exception("Null MainWindowViewModel in MainWindow()"); }
            if (gameSessionMap == null) { throw new Exception("Null GameSessionMap in MainWindow()"); }
            if (gameMonitor == null) { throw new Exception("Null GameMonitor in MainWindow()"); }

            _viewModel = mainWindowViewModel;
            _viewModel.CloseAction = new Action(() => this.Close());

            _gameSessionMap = gameSessionMap;
            _gameMonitor = gameMonitor;
            _launchWorker = new LaunchWorker(_worker, _gameSessionMap);
            _launchWorker.ReportAccountStatusEvent += (accountStatus, item) => UpdateAccountStatus(accountStatus, item);
            _launchWorker.ReportLaunchItemStatusEvent += LauncherReportingLaunchItemStatusEvent;
            _launchWorker.WorkerCompletedEvent += _worker_RunWorkerCompleted;
            _uicontext = SynchronizationContext.Current;

            _viewModel.OpeningSimpleLauncherEvent += () => this.Hide();
            _viewModel.LaunchingSimpleGameEvent += (li) => this.LaunchSimpleClient(li);

            _autoLaunchOnStart = autoLaunchOnStart ?? Properties.Settings.Default.AutoLaunchOnStart;

            InitializeComponent();
            DataContext = _viewModel;
            mainWindowViewModel.PropertyChanged += MainWindowViewModel_PropertyChanged;

            EnsureDataFoldersExist();

            PopulateServerList();

            LoadUserAccounts(initialLoad: true);
            LoadImages();
            ChangeBackgroundImageRandomly();

            SubscribeToGameMonitorEvents();
            _timer = new System.Timers.Timer(5000); // every five seconds
            _timer.Elapsed += _timer_Elapsed;
            StartStopTimerIfAutoChecked();

            if(_autoLaunchOnStart)
            {
                LaunchGame();
            }

            AppSettings.WpfWindowPlacementSetting.Persist(this, alreadySaved: () => _savedForUpdate);
        }

        private void LauncherReportingLaunchItemStatusEvent(GameStatusNotice statusNotice, LaunchItem launchItem, int serverIndex, int serverTotal)
        {
            if (statusNotice.IsFailure)
                Dispatcher.BeginInvoke(new Action(() => ShowErrorMessage(statusNotice.StatusText)));
            else if (!string.IsNullOrEmpty(statusNotice.StatusText))
                Dispatcher.BeginInvoke(new Action(() => lblWorkerProgress.Content =
                    string.Format("{0}/{1} - {2}", serverIndex, serverTotal, statusNotice.StatusText)));
        }

        void StartStopTimerIfAutoChecked()
        {
            _timer.Enabled = TryGetAutoRelaunch();
        }
        private bool TryGetAutoRelaunch()
        {
            try
            {
                return Properties.Settings.Default.AutoRelaunch;
            }
            catch
            {
                return false;
            }
        }

        void _timer_Elapsed(object sender, System.Timers.ElapsedEventArgs e)
        {
            if (IsLaunchDue())
            {
                InvokeLaunchOnAppropriateThread();
            }
        }
        private bool IsLaunchDue()
        {
            return _launchWorker.IsLaunchDue();
        }
        private void SubscribeToGameMonitorEvents()
        {
            _gameMonitor.GameDiedEvent += _gameMonitor_GameDiedEvent;
        }
        private void UnsubscribeToGameMonitorEvents()
        {
            _gameMonitor.GameDiedEvent -= _gameMonitor_GameDiedEvent;
        }
        private void _gameMonitor_GameDiedEvent(object sender, EventArgs e)
        {
            _launchWorker.RequestImmediateLaunch();
        }
        private void InvokeLaunchOnAppropriateThread()
        {
            Application.Current.Dispatcher.Invoke(() =>
                LaunchAllClientsOnAllServersOnThread());
        }

        private void PopulateServerList()
        {
            ServerManager.LoadServerLists();
            ImportProfileServersIfNeeded();
        }
        private void ImportProfileServersIfNeeded()
        {
            try
            {

                if (ServerManager.IsLoaded && !Properties.Settings.Default.HaveImportedProfileServers)
                {
                    var persister = new GameManagement.ServerPersister(ServerManager.GetServerDataFolder());
                    if (!persister.ImportProfileServers(GetAllProfileServerNames(), persister.GetWildWestServerList())) return;
                    Properties.Settings.Default.HaveImportedProfileServers = true;
                    Properties.Settings.Default.Save();
                }
            }
            catch (Exception exc)
            {
                Logger.WriteError("Failed to import profile servers: " + exc.ToString());
            }
        }
        private IList<string> GetAllProfileServerNames()
        {
            var serverNameSet = new HashSet<string>();
            var mgr = new ProfileManager();
            foreach (var profile in mgr.GetAllProfiles(requireAll: true))
            {
                foreach (var serverName in profile.GetAllServerNames())
                {
                    serverNameSet.Add(serverName);
                }
            }
            return serverNameSet.ToList();
        }

        private void MainWindow_OnLoaded(object sender, RoutedEventArgs e)
        {
            if (TryGetShowHelpAtStart())
            {
                DisplayHelpWindow();
            }
        }
        private bool TryGetShowHelpAtStart()
        {
            try
            {
                return Properties.Settings.Default.ShowHelpAtStart;
            }
            catch
            {
                return true;
            }
        }
        void MainWindowViewModel_PropertyChanged(object sender, PropertyChangedEventArgs e)
        {
            // TODO - this is a workaround
            if (e.PropertyName == "ShownUserAccounts")
            {
                this.lstUsername.ItemsSource = null;
                this.lstUsername.ItemsSource = _viewModel.ShownUserAccounts;
            }
            if (e.PropertyName == "AutoRelaunch")
            {
                StartStopTimerIfAutoChecked();
            }
            // Do not need to do anything if NeverKillClients is changed
        }
        private void LoadImages()
        {
            _Images.Clear();
            foreach(string filename in Directory.GetFiles("Images\\backgrounds\\", "*.jpg"))
            {
                _Images.Add(filename);
            }
        }

        private string PickRandomImage()
        {
            return _Images[_rand.Next(_Images.Count)];
        }

        private void ChangeBackgroundImageRandomly()
        {
            LoadImages();
            if(_Images.Count == 0) { return; }
            string imageName = PickRandomImage();
            //BigGrid.Background = MyTextBlock.Background;
            ImageBrush brush = new ImageBrush(
                new BitmapImage(
                    new Uri(imageName, UriKind.Relative)
                    ));
            ContentGrid.Background = brush;

        }

        private void EnsureDataFoldersExist()
        {
            // Ensure program data folder exists
            string specificFolder = Configuration.AppFolder;
            if (!Directory.Exists(specificFolder))
            {
                Directory.CreateDirectory(specificFolder);
            }
            // Ensure all data folders shared with filter exist
            ThwargFilter.FileLocations.EnsureAllDataFoldersExist();

            // Ensure profiles folder exists
            var mgr = new ProfileManager();
            mgr.EnsureProfileFolderExists();
        }

        /// <summary>
        /// Forward call to our LoadUserAccounts method on ui thread
        /// </summary>
        private void CallUiLoadUserAccounts()
        {
            object state = null;
            _uicontext.Post(new SendOrPostCallback(
                (obj) => LoadUserAccounts()), state);
        }
        private void CallUiNotifyAvailableCharactersChanged()
        {
            object state = null;
            _uicontext.Post(new SendOrPostCallback(
                (obj) => NotifyAvailableCharactersChanged()), state);
        }
        private void NotifyAvailableCharactersChanged()
        {
            _viewModel.NotifyAvailableCharactersChanged();
        }
        private void LoadUserAccounts(bool initialLoad = false)
        {
            if (!initialLoad && !_viewModel.SaveCurrentProfile()) return;
            _viewModel.CreateProfileIfDoesNotExist();
            ReloadKnownAccountsAndCharacters();
            try
            {
                _viewModel.LoadMostRecentProfile();
            }
            catch
            {
                ShowErrorMessage("Error loading profile");
            }
        }
        private void ReloadKnownAccountsAndCharacters()
        {
            if (_worker.IsBusy) _launchWorker.CancelForReload();
            _viewModel.ReloadAccounts(OldUsersFilePath);
            btnAddUsers.IsEnabled = btnEditUsers.IsEnabled = _viewModel.CanEditAccounts;
            RefreshClientPaths();
            lstUsername.ItemsSource = null;
            lstUsername.ItemsSource = _viewModel.KnownUserAccounts;
        }
        private void btnLaunch_Click(object sender, RoutedEventArgs e)
        {
            LaunchGame();
        }

        public void LaunchGameCommand(object sender, ExecutedRoutedEventArgs e)
        {
            LaunchGame();
        }
        private void RefreshClientPaths()
        {
            _gameMonitor.SetClientPaths(_viewModel.KnownUserAccounts.Select(a => a.Account), ServerManager.ServerList);
        }

        public void LaunchGame()
        {
            if (!_viewModel.RetryPendingProfileSave()) return;
            if (!_viewModel.CanLaunchProfile)
            {
                ShowErrorMessage("Reload the accounts and profile before launching.");
                return;
            }
            _viewModel.ClientFileLocation = txtLauncherLocation.Text;
            _clientExeLocation = _viewModel.ClientFileLocation;
            if (!CheckAccountsAndPasswords())
            {
                return;
            }
            LaunchAllClientsOnAllServersOnThread();
        }
        private bool CheckAccountsAndPasswords()
        {
            int count = 0;
            var accounts = new Dictionary<string, int>();
            int numberBlankPasswords = 0;
            foreach (var account in _viewModel.KnownUserAccounts)
            {
                if (account.AccountLaunchable)
                {
                    foreach (var server in account.SelectedServers)
                    {
                        if (server.ServerSelected)
                        {
                            accounts[account.AccountName] = 1;
                            ++count;
                        string client = LaunchItem.ResolvePath(server.CustomLaunchPath, account.Account.CustomLaunchPath, _clientExeLocation);
                        if (!File.Exists(client))
                        {
                            ShowErrorMessage("Game client missing: " + client);
                            return false;
                        }
                            if (string.IsNullOrWhiteSpace(account.AccountName))
                            {
                                // We try not to let this happen, so it should be very rare
                                ShowErrorMessage("Blank account not allowed");
                                return false;
                            }
                            if (string.IsNullOrEmpty(account.Password))
                            {
                                ++numberBlankPasswords;
                            }
                        }
                    }
                }
            }
            if (accounts.Keys.Count > 1 && numberBlankPasswords > 0)
            {
                ShowErrorMessage("Blank passwords are not allowed when launching multiple accounts");
                return false;
            }
            if (count == 0)
            {
                ShowErrorMessage("No accounts and servers selected");
                return false;
            }
            return true;
        }


        internal bool LaunchInProgress => _worker.IsBusy || _closing || _closeAfterLaunch;
        private bool _closeAfterLaunch;
        private bool _closing;
        private bool _savedForUpdate;
        private void _worker_RunWorkerCompleted(object sender, RunWorkerCompletedEventArgs e)
        {
            // Just wait - the game monitor checks the character periodically
            // and the account manager is subscribed on it for changes
            // _viewModel.ReloadCharacters();
            // _viewModel.NotifyAvailableCharactersChanged();
            // It would be nice to call NotifyAvailableCharactersChanged()
            // But the properties haven't actually changed yet
            // The characters file needs to be reread from disk & the properties updated from it
            // LoadUserAccounts();

            try
            {
                if (e.Cancelled)
                {
                    lblWorkerProgress.Content = "User Cancelled";
                    ClearLaunchQueue();
                }
                else if (e.Error != null)
                {
                    lblWorkerProgress.Content = string.Format("Error: {0}", e.Error.Message);
                }
                else
                {
                    lblWorkerProgress.Content = "Launcher Complete";
                }
                _gameMonitor.QueueReread();
            }
            finally
            {
                ClearLaunchQueue();
                EnableInterface(true);
                btnCancel.IsEnabled = false;
                if (_closeAfterLaunch) Close();
            }
        }
        private void ClearLaunchQueue()
        {
            {
                LaunchItem item;
                while (_launchConcurrentQueue.TryDequeue(out item))
                {
                }
            }
        }
        private void LaunchSimpleClient(LaunchItem launchItem)
        {
            if (!_viewModel.AccountsLoaded) return;
            if (_worker.IsBusy)
            {
                lblWorkerProgress.Content = "Launcher In Use";
                return;
            }
            else
            {
                Properties.Settings.Default.Save();
                RefreshClientPaths();
                _gameMonitor.DiscoverClients();
                _launchConcurrentQueue.Enqueue(launchItem);
                EnableInterface(false);
                btnCancel.IsEnabled = true;
                _launchWorker.LaunchQueue(_launchConcurrentQueue, _clientExeLocation);
            }
        }
        private void LaunchAllClientsOnAllServersOnThread()
        {
            if (_closeAfterLaunch || _closing || !_viewModel.CanLaunchProfile) return;
            _viewModel.ClientFileLocation = txtLauncherLocation.Text;
            _clientExeLocation = _viewModel.ClientFileLocation;
            if (_worker.IsBusy)
            {
                lblWorkerProgress.Content = "Launcher In Use";
            }
            else
            {
                Properties.Settings.Default.Save();
                if (!_viewModel.RecordProfileLaunch()) return;
                EnableInterface(false);
                btnCancel.IsEnabled = true;
                UpdateConcurrentQueue();
                _launchWorker.LaunchQueue(_launchConcurrentQueue, _clientExeLocation);
            }
        }
        private void UpdateConcurrentQueue()
        {
            RefreshClientPaths();
            var launchSorter = new LaunchSorter();
            var launchList = BuildLaunchList(_viewModel, _gameMonitor, _gameSessionMap);
            launchList = launchSorter.SortLaunchList(launchList);
            foreach (var item in launchList.GetLaunchList())
            {
                _launchConcurrentQueue.Enqueue(item);
            }
            _gameMonitor.QueueReread();
        }
        private void EnableInterface(bool enable)
        {
            btnLaunch.IsEnabled = enable;
            btnEditUsers.IsEnabled = btnAddUsers.IsEnabled = enable && _viewModel.CanEditAccounts;
            btnOpenUsers.IsEnabled = enable;
            btnLaunch.Visibility = enable ? Visibility.Visible : Visibility.Hidden;
            btnCancel.Visibility = enable ? Visibility.Hidden : Visibility.Visible;
        }
        /// <summary>
        /// Get all server/accounts that are checked to be launched
        /// AND that are not already running
        /// </summary>
        internal static LaunchSorter.LaunchList BuildLaunchList(MainWindowViewModel model, GameMonitor monitor, GameSessionMap sessions)
        {
            var launchList = new LaunchSorter.LaunchList();
            if (!model.CanLaunchProfile) return launchList;
            monitor.DiscoverClients();
            foreach (var account in model.KnownUserAccounts.Select(row => row.Account))
            {
                if (account.AccountLaunchable)
                {
                    foreach (var server in account.SelectedServers)
                    {
                        if (server.ServerSelected)
                        {
                            var state = sessions.GetGameSessionStateByServerAccount(serverName: server.ServerName, accountName: account.Name);
                            if (state != ServerAccountStatusEnum.None)
                            {
                                continue;
                            }
                            var launchItem = new LaunchItem()
                            {
                                Alias = account.Alias,
                                AccountName = account.Name,
                                Priority = account.Priority,
                                Password = account.Password,
                                ServerName = server.ServerName,
                                IpAndPort = server.ServerIpAndPort,
                                GameApiUrl = server.GameApiUrl,
                                LoginServerUrl = server.LoginServerUrl,
                                DiscordUrl = server.DiscordUrl,
                                EMU = server.EMU,
                                CharacterSelected = server.ChosenCharacter,
                                CustomLaunchPath = LaunchItem.ResolvePath(server.CustomLaunchPath, account.CustomLaunchPath, model.ClientFileLocation),
                                CustomPreferencePath = account.CustomPreferencePath,
                                RodatSetting = server.RodatSetting,
                                SecureSetting = server.SecureSetting
                            };
                            launchList.Add(launchItem);
                        }
                    }
                }
            }
            return launchList;
        }

        private void UpdateAccountStatus(ServerAccountStatusEnum status, LaunchItem launchItem)
        {
            Dispatcher.BeginInvoke(new Action(() => _viewModel.UpdateAccountStatus(launchItem.ServerName, launchItem.AccountName, status)));
        }
        public static void ShowErrorMessage(string msg)
        {
            ShowMessage(msg, "Warning", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        public static void ShowMessage(string msg)
        {
            ShowMessage(msg, "Info", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        public static void ShowMessage(string msg, string caption, MessageBoxButton button, MessageBoxImage image)
        {
            Application.Current.Dispatcher.Invoke(() =>
                MessageBox.Show(msg, caption, button, image));
        }
        private void OpenLauncherLocation()
        {
            _viewModel.ChooseLauncherLocation();
        }
        private void txtLauncherLocation_MouseDoubleClick(object sender, MouseButtonEventArgs e)
        {
            OpenLauncherLocation();
        }

        private void btnLauncherLocation_Click(object sender, RoutedEventArgs e)
        {
            OpenLauncherLocation();
        }

        private void ThwargLauncherMainWindow_Closing(object sender, System.ComponentModel.CancelEventArgs e)
        {
            if (_closing) return;
            if (_worker.IsBusy)
            {
                e.Cancel = true;
                _closeAfterLaunch = true;
                _launchWorker.CancelForShutdown();
                return;
            }

            if (!SaveWindow(false))
            {
                _closeAfterLaunch = false;
                e.Cancel = true;
                if (!IsVisible) Show();
                return;
            }
            _closing = true;
            UnsubscribeToGameMonitorEvents();
            _timer.Enabled = false;
        }

        internal bool SaveWindow(bool forUpdate)
        {
            if (forUpdate) AppSettings.WpfWindowPlacementSetting.CaptureForUpdate(this);
            if (!_viewModel.WindowClosing(forUpdate)) return false;
            Properties.Settings.Default.SelectedUser = lstUsername.SelectedIndex;
            Properties.Settings.Default.Save();
            return true;
        }

        internal void StopForUpdate()
        {
            _savedForUpdate = true;
            _closing = true;
            UnsubscribeToGameMonitorEvents();
            _timer.Enabled = false;
            IsEnabled = false;
        }

        private void btnAddUsers_Click(object sender, RoutedEventArgs e)
        {
            if (!_viewModel.SaveCurrentProfile()) return;
            MainWindowDisable();
            var dlg = new AddUsers(_viewModel.KnownUserAccounts.Select(x => x.Account), _viewModel.AccountRevision);
            dlg.ShowDialog();
            LoadUserAccounts();
            MainWindowEnable();
        }
        private void btnChooseProfile_Click(object sender, RoutedEventArgs e)
        {
            if (!_viewModel.SaveCurrentProfile()) return;
            MainWindowDisable();
            var dlg = new ChooseProfile(_viewModel);
            var result = dlg.ShowDialog();
            MainWindowEnable();
            if (result.HasValue && result.Value && !string.IsNullOrEmpty(dlg.ProfileNameChosen))
            {
                string desiredProfileName = dlg.ProfileNameChosen;
                _viewModel.GotoSpecificProfile(desiredProfileName);
            }

        }
        private void MainWindowDisable()
        {
            rctBlack.Fill = new SolidColorBrush(Colors.Gainsboro);
        }
        private void MainWindowEnable()
        {
            rctBlack.Fill = new SolidColorBrush(Colors.Black);
        }
        private void btnLogWindow_Click(object sender, RoutedEventArgs e)
        {
            _viewModel.DisplayLogWindow();
        }
        private void btnOpenUsers_Click(object sender, RoutedEventArgs e)
        {
            MainWindowDisable();

            var startInfo = new ProcessStartInfo("notepad", ClientArguments.Quote(_viewModel.AccountSourcePath));
            var notepadProcess = new Process() { StartInfo = startInfo };
            if (notepadProcess.Start())
            {
                notepadProcess.WaitForExit();
            }
            LoadUserAccounts();
            MainWindowEnable();
        }
        private void btnEditUsers_Click(object sender, RoutedEventArgs e)
        {
            if (!_viewModel.SaveCurrentProfile()) return;
            var acevm = _viewModel.CreateAccountEditor();

            AccountEditor dlg = new AccountEditor();
            dlg.DataContext = acevm;
            dlg.ShowDialog();
            LoadUserAccounts();
        }

        private void btnHelp_Click(object sender, RoutedEventArgs e)
        {
            DisplayHelpWindow();
        }
        private void btnCancel_Click(object sender, RoutedEventArgs e)
        {
            btnCancel.IsEnabled = false;
            _worker.CancelAsync();
        }
        private void DisplayHelpWindow()
        {
            _viewModel.DisplayHelpWindow();
        }

        private void txtProfileName_OnMouseDoubleClick(object sender, MouseButtonEventArgs e)
        {
            btnChooseProfile_Click(sender, e);
        }

        private void btnEditServers_Click(object sender, RoutedEventArgs e)
        {
            MainWindowDisable();

            EditServersViewModel vm = new EditServersViewModel();
            EditServersWindow win = new EditServersWindow(vm);
            win.ShowDialog();

            // Save any changes the user made to disk
            ServerManager.SaveServerListToDisk();

            if (vm.AddServerRequested)
            {
                var dlg = new AddServer();
                // AddServer saves anything added to disk (via ServerManager)
                var result = dlg.ShowDialog();
                if (IsTrue(result))
                {
                    PopulateServerList();
                    LoadUserAccounts(initialLoad: false);
                }
            }
            else if (vm.BrowseServerRequested)
            {
                var bsvm = new BrowseServerViewModel();
                var dlg = new BrowseServer();
                dlg.DataContext = bsvm;
                var result = dlg.ShowDialog();
                // Save any changes the user made to disk
                ServerManager.SaveServerListToDisk();
                // In case user added any servers
                PopulateServerList();
                LoadUserAccounts(initialLoad: false);
            }
            else if (vm.ServersDeleted)
            {
                PopulateServerList();
                LoadUserAccounts(initialLoad: false);
            }
            MainWindowEnable();
        }
        private void btnSimpleLaunch_Click(object sender, RoutedEventArgs e)
        {
            string exepath = Properties.Settings.Default.ACLocation;
            if (!System.IO.File.Exists(exepath))
            {
                MessageBox.Show("Client exe not found: " + exepath, "Launcher configuration error");
                //return;
            }
            _viewModel.CallSimpleLauncher();
            this.Hide();
        }
        private static bool IsTrue(bool? bval, bool defval = false)
        {
            return (bval.HasValue ? bval.Value : defval);
        }

        private void CheckRelaunch()
        {

        }
        private void RequestNavigateHandler(object sender, RequestNavigateEventArgs e)
        {
            try
            {
                Process.Start(new ProcessStartInfo(e.Uri.OriginalString));
                e.Handled = true;
            }
            catch (Exception exc)
            {
                MessageBox.Show("Url is not valid. Click the 'Edit Servers' button, and verify your DiscordUrl.", "Invalid URL");
            }
        }

        private void ListBox_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
        {
            if (!e.Handled)
            {
                e.Handled = true;
                var eventArg = new MouseWheelEventArgs(e.MouseDevice, e.Timestamp, e.Delta);
                eventArg.RoutedEvent = UIElement.MouseWheelEvent;
                eventArg.Source = sender;
                var parent = ((Control)sender).Parent as UIElement;
                parent.RaiseEvent(eventArg);
            }
        }
    }
}
