using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace ThwargLauncher
{
    internal class AccountManager
    {
        public ObservableCollection<UserAccount> UserAccounts = new ObservableCollection<UserAccount>();

        public delegate void SomeAccountLaunchableChanged(object sender, EventArgs e);
        public event SomeAccountLaunchableChanged SomeAccountLaunchableChangedEvent;

        private GameMonitor _gameMonitor;
        private object _locker = new object();

        internal readonly Action<string> ReportLoadProblem;
        internal event Action AccountsReloaded;
        public AccountManager(GameMonitor gameMonitor, Action<string> reportLoadProblem = null)
        {
            ReportLoadProblem = reportLoadProblem ?? MainWindow.ShowErrorMessage;
            _gameMonitor = gameMonitor;
            _gameMonitor.CharacterFileChanged += _gameMonitor_CharacterFileChanged;
        }

        void _gameMonitor_CharacterFileChanged()
        {
            ReloadCharacters();
        }
        internal string AccountRevision { get; private set; }
        public bool AccountsLoaded { get; private set; }
        public bool CanEditAccounts { get; private set; }
        public string SourcePath { get; private set; }
        public void ReloadAccounts(string oldUsersFilePath)
        {
            var parser = new AccountParser();
            List<UserAccount> accounts;
            string warning = null;
            AccountsLoaded = CanEditAccounts = false;
            try
            {
                accounts = parser.ReadOrMigrateAccounts(oldUsersFilePath);
                CanEditAccounts = parser.UnreadableLines.Count == 0;
                AccountsLoaded = CanEditAccounts || accounts.Count > 0;
                if (!CanEditAccounts)
                    warning = "Skipped unreadable accounts on lines " + string.Join(", ", parser.UnreadableLines) +
                        ". Only readable accounts are available. Repair the original file before editing accounts.";
            }
            catch (Exception exc)
            {
                accounts = new List<UserAccount>();
                warning = "Accounts could not be loaded. Launching and editing are disabled until reload.\n" + exc.Message;
            }
            SourcePath = parser.SourcePath != null && !CanEditAccounts ? parser.SourcePath : AccountParser.AccountFilePath;
            lock (_locker)
            {
                AccountRevision = parser.Revision;
                foreach (var previous in UserAccounts)
                {
                    previous.PropertyChanged -= Acct_PropertyChanged;
                    previous.Owner = null;
                }
                UserAccounts.Clear();
                foreach (var acct in accounts)
                {
                    acct.Owner = this;
                    UserAccounts.Add(acct);
                    acct.PropertyChanged += Acct_PropertyChanged;
                }
            }
            AccountsReloaded?.Invoke();
            if (warning != null)
            {
                Logger.WriteError(warning);
                ReportLoadProblem(warning + "\n" + SourcePath);
            }
        }
        internal void AcceptEdits(IEnumerable<UserAccount> retained, string revision)
        {
            var surviving = new HashSet<UserAccount>(retained);
            lock (_locker)
            {
                AccountRevision = revision;
                foreach (var removed in UserAccounts.Where(a => !surviving.Contains(a)).ToList())
                {
                    removed.Owner = null;
                    removed.PropertyChanged -= Acct_PropertyChanged;
                    UserAccounts.Remove(removed);
                }
            }
            AccountsReloaded?.Invoke();
        }

        private void Acct_PropertyChanged(object sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            if (e.PropertyName == "AccountLaunchable")
            {
                if (SomeAccountLaunchableChangedEvent != null)
                {
                    SomeAccountLaunchableChangedEvent(sender, e);
                }
            }
        }
        public void ReloadCharacters()
        {
            System.Windows.Application.Current.Dispatcher.BeginInvoke((Action)(() =>
            {
                ReloadCharactersOnPrimaryThead();
            }));
        }
        private void ReloadCharactersOnPrimaryThead()
        {
            var charBook = ThwargFilter.CharacterBook.ReadCharacters();
            if (charBook == null) { return;  }
            lock (_locker)
            {
                foreach (var uacct in UserAccounts)
                {
                    foreach (var srvr in uacct.Servers)
                    {
                        var currentNameList = srvr.AvailableCharacters.Where(x => x.Id != 0).Select(x => x.Name).ToList();
                        currentNameList.Sort();
                        var newCharDataList = charBook.GetCharacters(srvr.ServerName, uacct.Name);
                        if (newCharDataList == null) continue;
                        var newNameList = newCharDataList.CharacterList.Select(x => x.Name).ToList();
                        newNameList.Sort();
                        if (!currentNameList.SequenceEqual(newNameList))
                        {
                            uacct.LoadCharacterListFromThwargFilterData(srvr, newCharDataList);
                            srvr.NotifyAvailableCharactersChanged();
                        }
                    }
                }
            }
        }
    }
}
