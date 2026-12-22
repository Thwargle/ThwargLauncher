using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Text;
using System.Windows.Input;
using System.Windows.Data;
using CommonControls;
using System.Windows;
using System.Collections.ObjectModel;
using ThwargLauncher.AccountManagement;

namespace ThwargLauncher
{
    class SimpleLaunchWindowViewModel : INotifyPropertyChanged
    {
        private AccountManager _accountManager;
        private ObservableCollection<UserAcctViewModel> _userAccountViewModels = new ObservableCollection<UserAcctViewModel>();
        public event EventHandler RequestingMainViewEvent;
        public event EventHandler RequestingConfigureFileLocationEvent;
        public event LaunchGameDelegateMethod LaunchingEvent;
        public ICommand GotoMainViewCommand { get; private set; }
        public ICommand ConfigureFileLocationCommand { get; private set; }
        public ICommand BrowseServersCommand { get; private set; }
        public Action CloseAction { get; set; }
        public string ClientFileLocation
        {
            get
            {
                return TryGetClientFileLocation();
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
        private string TryGetClientFileLocation()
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

        public static SimpleLaunchWindowViewModel CreateViewModel(AccountManager accountManager)
        {
            var vmodel = new SimpleLaunchWindowViewModel(accountManager);
            return vmodel;
        }
        private SimpleLaunchWindowViewModel(AccountManager accountManager)
        {
            _accountManager = accountManager;
            var items = ServerManager.ServerList.Select(p => new SimpleServerItem(p)).ToList();
            //IEnumerable<ServerInfo> items = ServerManager.ServerList;
            _servers = new ObservableCollection<SimpleServerItem>(items);
            ServerManager.ServerList.CollectionChanged += ServerList_CollectionChanged;
            GotoMainViewCommand = new DelegateCommand(
                    PerformGotoMainView
                );
            ConfigureFileLocationCommand = new DelegateCommand(
                    PerformConfigureFileLocation
                );
            BrowseServersCommand = new DelegateCommand(
                    PerformBrowseServers
                );

            LoadFromSettings();
            _accountManager.AccountsReloaded += RefreshAccounts;
            RefreshAccounts();

            if (_servers.Count == 0)
            {
                PerformBrowseServers();
            }
        }

        private void ServerList_CollectionChanged(object sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
        {
            if (e.NewItems != null)
            {
                foreach (var serverObject in e.NewItems)
                {
                    var serverModel = serverObject as ServerModel;
                    var simpleServer = new SimpleServerItem(serverModel);
                    _servers.Add(simpleServer);
                }
            }
            if (e.OldItems != null)
            {
                foreach (var serverObject in e.OldItems)
                {
                    var serverModel = serverObject as ServerModel;
                    var simpleServerModel = _servers.FirstOrDefault(qq => qq.ServerItem.ServerId == serverModel.ServerId);
                    if (simpleServerModel != null)
                    {
                        _servers.Remove(simpleServerModel);
                    }
                }
            }
        }

        public void LoadFromSettings()
        {
            SimpleServerItem initialServer = null;
            try
            {
                UseDecal = Properties.Settings.Default.InjectDecal;
                ShowPassword = Properties.Settings.Default.ShowPassword;
                AccountName = Properties.Settings.Default.SimpleLaunch_Username;
                var protectedValue = Properties.Settings.Default.SimpleLaunch_WindowsPassword;
                Password = string.IsNullOrEmpty(protectedValue)
                    ? Properties.Settings.Default.SimpleLaunch_Password : SavedPassword.Unprotect(protectedValue);
                RememberPassword = !string.IsNullOrEmpty(Password);
                initialServer = _servers.FirstOrDefault(
                    x => x.GetHashCode() == Properties.Settings.Default.SimpleLaunch_ServerHashCode);
            }
            catch (Exception ex)
            {
                _passwordLoadFailed = true;
                Password = "";
                MainWindow.ShowErrorMessage("Unable to read the saved login. The previous password will be preserved. " + ex.Message);
            }
            SelectedServer = initialServer;
        }
        public void SaveToSettings(bool forUpdate = false)
        {
            Properties.Settings.Default.InjectDecal = UseDecal;
            Properties.Settings.Default.ShowPassword = ShowPassword;
            try { StoreLogin(Properties.Settings.Default); }
            catch (System.Security.Cryptography.CryptographicException) when (!forUpdate)
            {
                MainWindow.ShowErrorMessage("Windows could not protect the password. The previous login was preserved.");
            }
            Properties.Settings.Default.SimpleLaunch_ServerHashCode = SelectedServer != null ? SelectedServer.GetHashCode() : 0;
            Properties.Settings.Default.Save();
        }

        internal void StoreLogin(Properties.Settings settings)
        {
            if (_passwordLoadFailed && !RememberPassword) return;
            string protectedValue = RememberPassword && !string.IsNullOrEmpty(Password)
                ? SavedPassword.Protect(Password) : "";
            settings.SimpleLaunch_Username = AccountName;
            settings.SimpleLaunch_WindowsPassword = protectedValue;
            settings.SimpleLaunch_Password = "";
            _passwordLoadFailed = false;
        }

        private readonly ObservableCollection<SimpleServerItem> _servers;
        public ObservableCollection<SimpleServerItem> Servers { get { return _servers; } }
        public SimpleServerItem SelectedServer { get; set; }
        public string AccountName { get; set; }
        private bool _passwordLoadFailed;
        public bool RememberPassword { get; set; }
        public string Password { get; set; }
        public bool UseDecal { get; set; }
        private bool _showPassword;
        public bool ShowPassword
        {
            get { return _showPassword; }
            set
            {
                if (_showPassword != value)
                {
                    _showPassword = value;
                    OnPropertyChanged("ShowPassword");
                }
            }
        }
        public System.Windows.Visibility PasswordBoxVisibility { get { return ShowPassword ? Visibility.Hidden : Visibility.Visible; } }
        public System.Windows.Visibility TextPasswordBoxVisibility { get { return ShowPassword ? Visibility.Visible : Visibility.Hidden; } }
        public bool UseDecalEnabled { get { return DecalInjection.IsDecalInstalled(); } }

        private void OnPropertyChanged(string propertyName)
        {
            if (PropertyChanged != null)
                PropertyChanged(this, new PropertyChangedEventArgs(propertyName));
            if (propertyName == "ShowPassword")
            {
                OnPropertyChanged("PasswordBoxVisibility");
                OnPropertyChanged("TextPasswordBoxVisibility");
            }
        }
        public event PropertyChangedEventHandler PropertyChanged;
        public void PerformSimpleLaunch()
        {
            if (!_accountManager.AccountsLoaded)
            {
                _accountManager.ReportLoadProblem("Reload the accounts before launching.");
                return;
            }
            string path = Properties.Settings.Default.ACLocation;
            LaunchSimpleGame(path, SelectedServer.ServerItem, AccountName, Password);
        }
        private void LaunchSimpleGame(string path, ServerModel server, string account, string pwd)
        {
            SaveToSettings();
            var launchItem = new LaunchItem();
            launchItem.CustomLaunchPath = LaunchItem.ResolvePath(server.CustomLaunchPath, null, path);
            launchItem.ServerName = server.ServerName;
            launchItem.AccountName = account;
            launchItem.Password = pwd;
            launchItem.IpAndPort = server.ServerIpAndPort;
            launchItem.EMU = server.EMU;
            launchItem.CharacterSelected = null; // no character choices for SimpleLaunch, b/c that requires ThwargFilter
            launchItem.RodatSetting = server.RodatSetting;
            launchItem.SecureSetting = server.SecureSetting;
            launchItem.IsSimpleLaunch = true;

            if (LaunchingEvent == null) { throw new Exception("SimpleLaunchWindowViewModel.LaunchingEvent null"); }
            LaunchingEvent(launchItem);
        }
        private void PerformGotoMainView()
        {
            if (RequestingMainViewEvent != null)
            {
                if (!DecalInjection.IsDecalInstalled() || !DecalInjection.IsThwargFilterRegistered())
                {
                    StringBuilder warning = new StringBuilder();
                    if (!DecalInjection.IsDecalInstalled())
                    {
                        warning.Append("Decal is not installed properly. ");
                    }
                    if (!DecalInjection.IsThwargFilterRegistered())
                    {
                        warning.Append("ThwargFilter is not registered properly. ");
                    }
                    //Does not seem to work yet; investigate how decal saves enabled
                    //if (!DecalInjection.IsThwargFilterEnabled())
                    //{
                    //    warning.Append("ThwargFilter appears to be disabled. ");
                    //}
                    warning.Append("This may cause issues (such as clients being continually restarted) in advanced mode. Are you sure you want to continue to advanced mode?");
                    if (MessageBox.Show(warning.ToString(), "Configuration issue", MessageBoxButton.YesNo, MessageBoxImage.Error) != MessageBoxResult.Yes)
                    {
                        return;
                    }
                }
                RequestingMainViewEvent(this, new EventArgs());
            }
        }
        private void PerformConfigureFileLocation()
        {
            if (RequestingConfigureFileLocationEvent != null)
            {
                RequestingConfigureFileLocationEvent(this, new EventArgs());
                OnPropertyChanged("ClientFileLocation");
            }
        }
        private void PerformBrowseServers()
        {
            var bsvm = new BrowseServerViewModel();
            var dlg = new BrowseServer();
            dlg.DataContext = bsvm;
            var result = dlg.ShowDialog();
            ServerManager.SaveServerListToDisk();
        }
        public void RefreshAccounts()
        {
            // A remembered or typed login may use the same name on a different
            // realm. Only follow an explicit, unedited list selection.
            bool fromList = _chosenAccountName != null && _chosenAccountName == AccountName && _chosenPassword == Password;
            string previousName = fromList ? AccountName : null;
            _chosenAccountName = _chosenPassword = null;
            SelectedAccount = null;
            foreach (var old in _userAccountViewModels) old.Detach();
            _userAccountViewModels.Clear();
            foreach (var account in _accountManager.UserAccounts)
                _userAccountViewModels.Add(new UserAcctViewModel(account));

            if (!_accountManager.AccountsLoaded ||
                (!_accountManager.CanEditAccounts && !_userAccountViewModels.Any(a => a.AccountName == AccountName)))
            {
                AccountName = Password = "";
                RememberPassword = false;
                _passwordLoadFailed = true;
                OnPropertyChanged("AccountName");
                OnPropertyChanged("Password");
                OnPropertyChanged("RememberPassword");
                OnPropertyChanged("SelectedAccount");
                return;
            }
            if (previousName == null) return;
            SelectedAccount = _userAccountViewModels.FirstOrDefault(a => a.AccountName == previousName);
            _chosenAccountName = SelectedAccount?.AccountName;
            AccountName = _chosenAccountName ?? "";
            _chosenPassword = Password = SelectedAccount?.Password ?? "";
            OnPropertyChanged("AccountName");
            OnPropertyChanged("Password");
            OnPropertyChanged("SelectedAccount");
        }

        public ObservableCollection<UserAcctViewModel> AccountList
        {
            get
            {
                return _userAccountViewModels;
            }
        }
        private ICommand ChooseAccountCommand;
        public ICommand ChooseAccount
        {
            get
            {
                if (ChooseAccountCommand == null)
                {
                    // Tried but failed: new DelegateCommand<UserAcctViewModel>(x => { PerformChooseAccount(x as UserAcctViewModel); });
                    ChooseAccountCommand = new DelegateCommand(PerformChooseAccount);
                }
                return ChooseAccountCommand;
            }
        }
        private string _chosenAccountName;
        private string _chosenPassword;
        public UserAcctViewModel SelectedAccount { get; set; }
        private void PerformChooseAccount()
        {
            var uavm = SelectedAccount;
            if (uavm != null)
            {
                _chosenAccountName = AccountName = uavm.AccountName;
                OnPropertyChanged("AccountName");
                _chosenPassword = Password = uavm.Password;
                OnPropertyChanged("Password");
            }
        }

    }
}
