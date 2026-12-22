using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Text;
using System.Windows;
using System.Windows.Input;
using CommonControls;

namespace ThwargLauncher
{
    public delegate void HandleEvent();
    public delegate void LaunchGameDelegateMethod(LaunchItem launchItem);
    class MainWindowViewModel : INotifyPropertyChanged
    {
        public event HandleEvent OpeningSimpleLauncherEvent;
        public event LaunchGameDelegateMethod LaunchingSimpleGameEvent;
        public event HandleEvent RequestShowMainWindowEvent;
        public Action CloseAction { get; set; }
        public string ClientFileLocation
        {
            get
            {
                return GetACLocation();
            }
            set
            {
                if (Properties.Settings.Default.ACLocation != value)
                {
                    Properties.Settings.Default.ACLocation = value;
                    Properties.Settings.Default.Save();
                    OnPropertyChanged("ClientFileLocation");
                }
            }
        }
        private string GetACLocation()
        {
            try
            {
                return Properties.Settings.Default.ACLocation;
            }
            catch
            {
                return @"C:\Turbine\Asheron's Call\acclient.exe";
            }
        }

        public bool AutoRelaunch
        {
            get { return GetAutoRelaunch(); }
            set
            {
                if (Properties.Settings.Default.AutoRelaunch != value)
                {
                    Properties.Settings.Default.AutoRelaunch = value;
                    Properties.Settings.Default.Save();
                    OnPropertyChanged("AutoRelaunch");
                }
            }
        }
        public bool NeverKillClients
        {
            get { return GetNeverKillClients(); }
            set
            {
                if (Properties.Settings.Default.NeverKillClients != value)
                {
                    Properties.Settings.Default.NeverKillClients = value;
                    Properties.Settings.Default.Save();
                    OnPropertyChanged("NeverKillClients");
                }
            }
        }
        public bool ShowCheckedAccounts
        {
            get { return GetShowCheckedAccounts(); }
            set
            {
                if (Properties.Settings.Default.ShowCheckedAccounts != value)
                {
                    Properties.Settings.Default.ShowCheckedAccounts = value;
                    Properties.Settings.Default.Save();
                    OnPropertyChanged("ShownUserAccounts");
                }
            }
        }
        private bool GetAutoRelaunch()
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
        private bool GetNeverKillClients()
        {
            try
            {
                return Properties.Settings.Default.NeverKillClients;
            }
            catch
            {
                return false;
            }
        }
        private bool GetShowCheckedAccounts()
        {
            try
            {
                return Properties.Settings.Default.ShowCheckedAccounts;
            }
            catch
            {
                return false;
            }
        }

        private AccountManager _accountManager;
        private GameSessionMap _gameSessionMap;
        private Configurator _configurator;
        HelpWindow _helpWindow = null;
        LogViewerViewModel _logViewerViewmodel = new LogViewerViewModel();
        LogViewerWindow _logViewer = null;
        SimpleLaunchWindow _simpleLaunchWindow = null;
        SimpleLaunchWindowViewModel _simpleLaunchViewModel = null;
        private bool _switchingToMainWindow = false;
        private ObservableCollection<UserAcctViewModel> _userAccountViewModels = new ObservableCollection<UserAcctViewModel>();

        public MainWindowViewModel(AccountManager accountManager, GameSessionMap gameSessionMap, Configurator configurator)
        {
            if (accountManager == null) { throw new ArgumentException("Null AccountManager in MainWindowViewModel()", "accountManager"); }
            if (gameSessionMap == null) { throw new ArgumentException("Null GameSessionMap in MainWindowViewModel()", "gameSessionMap"); }
            if (configurator == null) { throw new ArgumentException("Null Configurator in MainWindowViewModel()", "configurator"); }

            _accountManager = accountManager;
            _gameSessionMap = gameSessionMap;
            _configurator = configurator;

            _accountManager.UserAccounts.CollectionChanged += UserAccountsCollectionChanged;
            _accountManager.SomeAccountLaunchableChangedEvent += accountManager_SomeAccountLaunchableChangedEvent;

            NewProfileCommand = new DelegateCommand(CreateNewProfile);
            NextProfileCommand = new DelegateCommand(GoToNextProfile);
            PrevProfileCommand = new DelegateCommand(GoToPrevProfile);
            DeleteProfileCommand = new DelegateCommand(DeleteProfile);
            EditCharactersCommand = new DelegateCommand(EditCharacters);
            LoadStatusSymbols();
        }

        private void accountManager_SomeAccountLaunchableChangedEvent(object sender, EventArgs e)
        {
            OnPropertyChanged("KnownUserAccounts");
        }

        void UserAccountsCollectionChanged(object sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
        {
            if (e.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Reset)
            {
                foreach (var old in _userAccountViewModels) old.Detach();
                _userAccountViewModels.Clear();
                return;
            }
            if (e.OldItems != null)
            {
                foreach (UserAccount ua in e.OldItems)
                {
                    UserAcctViewModel avm = _userAccountViewModels.FirstOrDefault(vm => vm.Account == ua);
                    if (avm != null)
                    {
                        avm.Detach();
                        _userAccountViewModels.Remove(avm);
                    }
                }
            }
            if (e.NewItems != null)
            {
                foreach (UserAccount ua in e.NewItems)
                {
                    UserAcctViewModel avm = new UserAcctViewModel(ua);
                    _userAccountViewModels.Add(avm);
                }
            }
        }
        private void CreateNewProfile()
        {
            if (!SaveCurrentProfile()) return;
            ProfileManager mgr = new ProfileManager();
            var newProfile = mgr.CreateNewProfile();
            GotoProfile(newProfile);
        }
        private void DeleteProfile()
        {
            //Confirm Delete
            if (MessageBox.Show("Are you sure you want to delete the " + CurrentProfileName + " profile?", "Confirm Delete", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;

            DeleteProfileByName(CurrentProfile.Name);
        }
        public void DeleteProfileByName(string profileName)
        {
            if (!RetryPendingProfileSave()) return;
            ProfileManager mgr = new ProfileManager();
            var nextProfile = mgr.GetPrevProfile(profileName);

            if (nextProfile == null)
            {
                nextProfile = mgr.CreateNewProfile();
            }

            var profileNametoDelete = profileName;

            GotoProfile(nextProfile);
            mgr.DeleteProfile(profileNametoDelete);
        }
        public void GoToNextProfile()
        {
            if (!SaveCurrentProfile()) return;
            ProfileManager mgr = new ProfileManager();
            var newProfile = mgr.GetNextProfile(CurrentProfile.Name);
            if (newProfile != null)
            {
                GotoProfile(newProfile);
            }
        }
        private void GoToPrevProfile()
        {
            if (!SaveCurrentProfile()) return;
            ProfileManager mgr = new ProfileManager();
            var newProfile = mgr.GetPrevProfile(CurrentProfile.Name);
            if (newProfile != null)
            {
                GotoProfile(newProfile);
            }
        }
        public void GotoSpecificProfile(string profileName)
        {
            if (RetryPendingProfileSave()) GotoProfileByName(profileName);
        }
        private void GotoProfile(Profile profile)
        {
            GotoProfileByName(profile.Name);
        }
        private void GotoProfileByName(string profileName)
        {
            Properties.Settings.Default.LastProfileName = profileName;
            Properties.Settings.Default.Save();
            LoadMostRecentProfile();
        }
        internal void ProfileMetadataChanged(string oldName, Profile edited)
        {
            if (_profileLoadFailed || CurrentProfile == null ||
                !string.Equals(CurrentProfileName, oldName, StringComparison.OrdinalIgnoreCase)) return;
            bool renamed = CurrentProfile.Name != edited.Name;
            CurrentProfile = edited;
            ApplyCurrentProfileToModel();
            if (!renamed) return;
            Properties.Settings.Default.LastProfileName = edited.Name;
            Properties.Settings.Default.Save();
            OnPropertyChanged(nameof(CurrentProfileName));
        }

        public bool RecordProfileLaunch()
        {
            CurrentProfile.LastLaunchedDate = DateTime.UtcNow;
            return SaveCurrentProfile();
        }

        public ObservableCollection<UserAcctViewModel> ShownUserAccounts
        {
            get
            {
                if (GetShowCheckedAccounts())
                {
                    if (CurrentProfile == null) { return new ObservableCollection<UserAcctViewModel>(); }
                    var accounts = _userAccountViewModels.Where(a => a.AccountLaunchable).ToList();
                    return new ObservableCollection<UserAcctViewModel>(accounts);
                }
                else
                {
                    return _userAccountViewModels;
                }
            }
        }
        public ObservableCollection<UserAcctViewModel> KnownUserAccounts
        {
            get
            {
                return _userAccountViewModels;
            }
        }
        public string SelectedUserAccountName { get; set; }
        private Profile CurrentProfile { get; set; }
        public string CurrentProfileName
        {
            get { return (CurrentProfile != null ? CurrentProfile.Name : ""); }
            set {
                if (!_profileLoadFailed && CurrentProfile != null && CurrentProfile.Name != value)
                {
                    if (!SaveCurrentProfile()) return;
                    var profileManager = new ProfileManager();

                    bool renamed = profileManager.RenameProfile(CurrentProfile, value);

                    if (renamed)
                    {
                        Properties.Settings.Default.LastProfileName = value;
                        OnPropertyChanged("CurrentProfileName");
                    }
                }
            }
        }
        public ICommand NextProfileCommand { get; private set; }
        public ICommand PrevProfileCommand { get; private set; }
        public ICommand NewProfileCommand { get; private set; }
        public ICommand DeleteProfileCommand { get; private set; }
        public ICommand EditCharactersCommand { get; private set; }

        private void OnPropertyChanged(string propertyName)
        {
            if (PropertyChanged != null)
            {
                PropertyChanged(this, new PropertyChangedEventArgs(propertyName));
            }
            // dependent properties
            if (propertyName == "KnownUserAccounts")
            {
                OnPropertyChanged("ShownUserAccounts");
            }
        }
        public event PropertyChangedEventHandler PropertyChanged;

        public void ApplyCurrentProfileToModel()
        {
            foreach (var account in KnownUserAccounts)
            {
                account.AccountLaunchable = CurrentProfile.RetrieveAccountState(account.AccountName);
                foreach (var server in account.Servers)
                {
                    var charSetting = CurrentProfile.RetrieveCharacterSetting(accountName: account.AccountName, serverName: server.ServerName);
                    var state = _gameSessionMap.GetGameSessionStateByServerAccount(server.ServerName, account.AccountName);
                    server.SetAccountServerStatus(state, GetStatusSymbol(state));
                    server.ServerSelected = charSetting != null && charSetting.Active;
                    server.ChosenCharacter = string.IsNullOrEmpty(charSetting?.ChosenCharacter) ? "None" : charSetting.ChosenCharacter;
                }
            }
            OnPropertyChanged("KnownUserAccounts");
        }
        public void ReloadCharacters()
        {
            _accountManager.ReloadCharacters();
        }
        public bool AccountsLoaded => _accountManager.AccountsLoaded;
        public bool CanEditAccounts => _accountManager.CanEditAccounts;
        public bool CanLaunchProfile => AccountsLoaded && !_profileLoadFailed && !_profileSaveFailed && CurrentProfile != null;
        internal bool RetryPendingProfileSave() => !_profileSaveFailed || SaveCurrentProfile();
        internal AccountManagement.AccountEditorViewModel CreateAccountEditor()
        {
            return new AccountManagement.AccountEditorViewModel(_accountManager.UserAccounts, _accountManager.AccountRevision);
        }
        internal string AccountRevision => _accountManager.AccountRevision;
        public string AccountSourcePath => _accountManager.SourcePath;
        public void ReloadAccounts(string oldUsersFilePath)
        {
            if (!RetryPendingProfileSave()) return;
            SelectedUserAccountName = "";
            _accountManager.ReloadAccounts(oldUsersFilePath);
        }
        public void UpdateProfileFromCurrentModelSettings()
        {
            var renames = KnownUserAccounts.Where(a => a.ProfileAccountName != a.AccountName)
                .GroupBy(a => a.ProfileAccountName).Where(g => g.Count() == 1)
                .ToDictionary(g => g.Key, g => g.Single().AccountName);
            if (renames.Count > 0) CurrentProfile.RenameAccounts(renames);
            foreach (var account in this.KnownUserAccounts)
            {
                account.ProfileAccountName = account.AccountName;
                CurrentProfile.StoreAccountState(account.AccountName, account.AccountLaunchable);
                foreach (var server in account.Servers)
                {
                    var charSetting = new CharacterSetting();
                    charSetting.AccountName = account.AccountName;
                    // Preserve the profile's original server key for older launchers.
                    charSetting.ServerName = CurrentProfile.RetrieveCharacterSetting(account.AccountName, server.ServerName)
                        ?.ServerName ?? server.ServerName;
                    charSetting.Active = server.ServerSelected;
                    charSetting.ChosenCharacter = server.ChosenCharacter;
                    CurrentProfile.StoreCharacterSetting(charSetting);
                }
            }
        }
        public void ReloadCurrentProfile()
        {
            if (SaveCurrentProfile()) LoadMostRecentProfile();
        }
        public void LoadMostRecentProfile()
        {
            if (!RetryPendingProfileSave()) return;
            string profileName = GetLastProfileName();
            LoadProfile(profileName);
        }
        private string GetLastProfileName()
        {
            try
            {
                string profileName = Properties.Settings.Default.LastProfileName;
                return profileName;
            }
            catch
            {
                return null;
            }
        }
        private bool _profileLoadFailed;
        private bool _profileSaveFailed;
        private void LoadProfile(string profileName)
        {
            string previousProfileName = CurrentProfileName;
            var manager = new ProfileManager();
            try
            {
                if (string.IsNullOrEmpty(profileName)) profileName = "Default";
                var profile = manager.Load(profileName);
                if (profile == null && profileName != "Default") profile = manager.Load("Default");
                CurrentProfile = profile ?? new Profile();
                CurrentProfile.ActivateProfile();
                _profileLoadFailed = false;
            }
            catch (Exception exc)
            {
                _profileLoadFailed = true;
                if (CurrentProfile == null) CurrentProfile = new Profile();
                _accountManager.ReportLoadProblem("Could not read profile " + profileName +
                    ". Saving and launching this profile are disabled until it reloads. " + exc.Message);
            }
            ApplyCurrentProfileToModel();
            if (previousProfileName != CurrentProfileName) OnPropertyChanged("CurrentProfileName");
        }
        public bool WindowClosing(bool forUpdate = false)
        {
            if (!SaveCurrentProfile(forUpdate)) return false;
            foreach (var acct in _userAccountViewModels)
            {
                acct.SaveSettings();
            }
            var settings = PersistenceHelper.SettingsFactory.Get();
            settings.Save();
            return true;
        }

        // A failed read must allow a reload without writing partial rows. A failed
        // write must preserve the live rows until the user can retry the save.
        public bool SaveCurrentProfile(bool forUpdate = false)
        {
            if (!AccountsLoaded || _profileLoadFailed || CurrentProfile == null || !CanEditAccounts)
            {
                if (forUpdate) throw new InvalidOperationException("Reload your accounts and profile before updating.");
                return true;
            }
            UpdateProfileFromCurrentModelSettings();

            try
            {
                var manager = new ProfileManager();
                try { manager.Save(CurrentProfile); }
                catch (ProfileManager.ConflictException) when (!forUpdate)
                {
                    // Never overwrite a newer profile or rotate its backup. Keep
                    // the local selections editable, and stop the pending action.
                    string oldName = CurrentProfile.Name;
                    CurrentProfile = manager.SaveRecoveryCopy(CurrentProfile);
                    _profileSaveFailed = false;
                    OnPropertyChanged(nameof(CurrentProfileName));
                    _accountManager.ReportLoadProblem("Profile " + oldName + " changed on disk. Your open selections were saved as " +
                        CurrentProfile.Name + ". Check your selection before continuing.");
                    return false;
                }
                Properties.Settings.Default.LastProfileName = CurrentProfile.Name;
                Properties.Settings.Default.Save();
                _profileSaveFailed = false;
                return true;
            }
            catch (Exception exc) when (exc is System.IO.IOException || exc is UnauthorizedAccessException ||
                exc is System.Configuration.ConfigurationErrorsException)
            {
                // Leave the live selections editable and retryable if setup is aborted.
                if (forUpdate) throw;
                _profileSaveFailed = true;
                _accountManager.ReportLoadProblem("Could not save profile " + CurrentProfile.Name +
                    ". Your changes are still open. Retry after correcting the problem. " + exc.Message);
                return false;
            }
        }
        public void CreateProfileIfDoesNotExist()
        {
            ProfileManager mgr = new ProfileManager();
            string profileName = CurrentProfileName;
            if (string.IsNullOrEmpty(profileName))
            {
                profileName = "Default";
            }
            mgr.CreateProfileIfDoesNotExist(profileName);
        }

        internal void UpdateAccountStatus(string serverName, string accountName, ServerAccountStatusEnum status)
        {
            AccountServer acctServer = FindServer(serverName, accountName);
            if (acctServer != null)
            {
                string symbol = GetStatusSymbol(status);
                Server server = acctServer.tServer;
                server.SetAccountServerStatus(status, symbol);
                if (DateTime.UtcNow - server.LastStatusSummaryChangedNoticeUtc > TimeSpan.FromSeconds(2.0))
                {
                    server.NotifyOfStatusSummaryChanged();
                }
                acctServer.tAccount.NotifyAccountSummaryChanged();
            }
        }
        internal void ExecuteGameCommand(string serverName, string accountName, string command)
        {
            AccountServer acctServer = FindServer(serverName, accountName);
            if (acctServer == null) { return; }
            Logger.WriteInfo(string.Format(
                "QQQ - not currently invoked -- Command received from server='{0}', account='{1}': {2}",
                serverName, accountName, command));
            // TODO
            // write code to implement commands from game to launcher
            if (acctServer != null)
            {
            }
            else
            {
                Logger.WriteError("Command received from unknown server/account");
            }
        }
        class AccountServer { public Server tServer; public UserAccount tAccount; }
        private AccountServer FindServer(string serverName, string accountName)
        {
            var account = KnownUserAccounts.FirstOrDefault(x => x.AccountName == accountName);
            if (account == null) { return null; }
            var server = account.Servers.FirstOrDefault(x => x.ServerName == serverName);
            if (server == null) { return null; }
            AccountServer acctServer = new AccountServer() { tAccount = account.Account, tServer = server };
            return acctServer;
        }
        public void NotifyAvailableCharactersChanged()
        {
            foreach (var userAcct in KnownUserAccounts)
            {
                foreach (var server in userAcct.Servers)
                {
                    server.NotifyAvailableCharactersChanged();
                }
            }
        }
        private string _SessionStatusNone;
        private string _SessionStatusStarting;
        private string _SessionStatusRunning;
        private string _SessionStatusWarning;
        private void LoadStatusSymbols()
        {
            _SessionStatusNone = ConfigSettings.GetConfigString("SessionStatusNone", "🎻");
            _SessionStatusStarting = ConfigSettings.GetConfigString("SessionStatusStarting", "=");
            _SessionStatusRunning = ConfigSettings.GetConfigString("SessionStatusRunning", "✔");
            _SessionStatusWarning = ConfigSettings.GetConfigString("SessionStatusWarning", "☔");

        }
        private string GetStatusSymbol(ServerAccountStatusEnum status)
        {
            switch (status)
            {
                case ServerAccountStatusEnum.None: return _SessionStatusNone;
                case ServerAccountStatusEnum.Starting: return _SessionStatusStarting;
                case ServerAccountStatusEnum.Running: return _SessionStatusRunning;
                case ServerAccountStatusEnum.Warning: return _SessionStatusWarning;
                default:
                    return "✖";
            }
        }
        public void DisplayHelpWindow()
        {
            try
            {
                if (_helpWindow == null)
                {
                    var hwvm = new HelpWindowViewModel(_configurator);
                    _helpWindow = new HelpWindow(hwvm);
                    _helpWindow.Closing += (s, e) => _helpWindow = null;
                }
                _helpWindow.Activate();
                _helpWindow.Show();
            }
            catch (Exception exc)
            {
                Logger.WriteError("DisplayHelpWindow exception: {0}", exc);
            }
        }
        public void DisplaySimpleLauncher()
        {
            if (_simpleLaunchWindow == null)
            {
                if (_simpleLaunchViewModel == null)
                {
                    _simpleLaunchViewModel = SimpleLaunchWindowViewModel.CreateViewModel(_accountManager);
                    _simpleLaunchViewModel.LaunchingEvent += OnRequestExecuteSimpleLaunch;
                    _simpleLaunchViewModel.RequestingMainViewEvent += OnSimpleLaunchRequestMainView;
                    _simpleLaunchViewModel.RequestingConfigureFileLocationEvent += OnSimpleLaunchRequestConfigureFileLocation;
                }
                else
                {
                    _simpleLaunchViewModel.RefreshAccounts();
                }
                _simpleLaunchWindow = new SimpleLaunchWindow(_simpleLaunchViewModel);
                _simpleLaunchWindow.Closing += OnSimpleLaunchWindowClosing;
            }
            try
            {
                Properties.Settings.Default.LastUsedSimpleLaunch = true;
            }
            catch
            {
            }
            _simpleLaunchWindow.Show();
            if (OpeningSimpleLauncherEvent != null)
                OpeningSimpleLauncherEvent();
        }

        private void OnSimpleLaunchRequestConfigureFileLocation(object sender, EventArgs e)
        {
            ChooseLauncherLocation();
        }

        void OnSimpleLaunchRequestMainView(object sender, EventArgs e)
        {
            RequestShowMainWindow();
        }
        public void CallSimpleLauncher()
        {
            DisplaySimpleLauncher();
        }

        void OnSimpleLaunchWindowClosing(object sender, CancelEventArgs e)
        {
            _simpleLaunchWindow = null;
            if (!_switchingToMainWindow)
            {
                if (CloseAction == null) { throw new Exception("Null CloseAction in OnSimpleLaunchWindowClosing"); }
                CloseAction();
            }
        }
        private void RequestShowMainWindow()
        {
            Properties.Settings.Default.LastUsedSimpleLaunch = false;
            _switchingToMainWindow = true;
            if (_simpleLaunchViewModel != null)
            {
                _simpleLaunchViewModel.CloseAction();
            }
            if (RequestShowMainWindowEvent != null)
            {
                RequestShowMainWindowEvent();
            }
            _switchingToMainWindow = false;
        }
        private void EditCharacters()
        {
            var vm = new AccountManagement.EditCharactersViewModel(_accountManager);
            var win = new AccountManagement.EditCharactersWindow(vm);
            win.Show();
        }

        void OnRequestExecuteSimpleLaunch(LaunchItem launchItem)
        {
            if (LaunchingSimpleGameEvent == null) { throw new Exception("MainWindowViewModel null LaunchingSimpleGameEvent"); }
            LaunchingSimpleGameEvent(launchItem);
        }

        public void DisplayLogWindow()
        {
            if (_logViewer == null)
            {
                _logViewer = new LogViewerWindow(_logViewerViewmodel);
                _logViewer.Closing += _logViewer_Closing;
            }
            _logViewer.Show();
        }

        void _logViewer_Closing(object sender, CancelEventArgs e)
        {
            _logViewer = null;
        }
        public void ShutSubsidiaryWindows()
        {
            if (_logViewer != null)
            {
                _logViewer.Close();
                _logViewer = null;
            }
            if (_helpWindow != null)
            {
                _helpWindow.Close();
                _helpWindow = null;
            }
        }
        public void ChooseLauncherLocation()
        {
            // Create OpenFileDialog
            Microsoft.Win32.OpenFileDialog dlg = new Microsoft.Win32.OpenFileDialog();
            dlg.InitialDirectory = "C:\\Turbine\\Asheron's Call";

            // Set filter for file extension and default file extension
            dlg.DefaultExt = ".exe";
            dlg.Filter = "Executables (exe)|*.exe|All files (*.*)|*.*";

            // Display OpenFileDialog by calling ShowDialog method
            Nullable<bool> result = dlg.ShowDialog();

            // Get the selected file name and display in a TextBox
            if (result == true)
            {
                ClientFileLocation = dlg.FileName;
            }
        }
    }
}
