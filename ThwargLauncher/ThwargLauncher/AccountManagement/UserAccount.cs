using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;
using ThwarglePropertyExtensions;

namespace ThwargLauncher
{
    public class UserAccount : INotifyPropertyChanged
    {
        // Set only on the live rows. Detached editor copies and file records
        // do not carry an owner or persist this reference.
        internal AccountManager Owner { get; set; }
        public UserAccount(string accountName)
        {
            this.Name = accountName;
        }
        public UserAccount(string name, string password)
        {
            this.Name = name;
            this.Password = password;
        }
        public bool IsServerEnabled(string serverName)
        {
            string propName = serverName + "Enabled";
            string value = GetPropertyByName(propName);
            if (string.IsNullOrEmpty(value)) { return false; }
            return bool.Parse(value);
        }
        public void SetServerEnabled(string serverName, bool enabled)
        {
            string propName = serverName + "Enabled";
            SetPropertyByName(propName, enabled.ToString());
        }
        private void InitializeMe(ThwargFilter.CharacterBook characterBook)
        {
            foreach (var serverItem in ServerManager.ServerList)
            {
                //TODO: Actual Server Selection
                //if (!IsServerEnabled(serverName)) { continue; }
                // Get characters from dll
                ThwargFilter.ServerCharacterListByAccount charlist = null;
                if (characterBook != null)
                {
                    charlist = characterBook.GetCharacters(serverName: serverItem.ServerName, accountName: this.Name);
                }
                // Construct server & character data
                var server = new Server(this, serverItem);

                server.ChosenCharacter = "None";

                LoadCharacterListFromThwargFilterData(server, charlist);
                if (charlist != null)
                {
                    this.ZoneId = charlist.ZoneId; // recording this each time through this loop, but it will be the same so that is okay
                }
                server.PropertyChanged += ServerPropertyChanged;
                // Record data
                _servers.Add(server);
            }
        }
        public void LoadCharacterListFromThwargFilterData(Server server, ThwargFilter.ServerCharacterListByAccount charlist)
        {
            server.AvailableCharacters.Clear();
            //create and add a default character of none.
            var defaultChar = new AccountCharacter()
            {
                Id = 0,
                Name = "None"
            };
            server.AvailableCharacters.Add(defaultChar);

            if (charlist != null)
            {
                List<ThwargFilter.Character> filterChars = charlist.CharacterList;
                if (filterChars != null)
                {
                    foreach (var dllChar in filterChars)
                    {
                        var acctChar = new AccountCharacter()
                        {
                            Id = 99, // TODO - not used
                            Name = dllChar.Name
                        };
                        server.AvailableCharacters.Add(acctChar);
                    }
                }
            }
        }
        /// <summary>
        /// Used to load data from file on disk
        /// </summary>
        public void LoadAllProperties(ThwargFilter.CharacterBook characterBook, Dictionary<string, string> properties)
        {
            foreach (KeyValuePair<string, string> property in properties)
            {
                _properties[property.Key] = property.Value;
            }
            InitializeMe(characterBook);
        }

        public void NotifyAccountSummaryChanged()
        {
            OnPropertyChanged("AccountSummary");
        }
        public void NotifyAvailableCharactersChanged()
        {
            OnPropertyChanged("AvailableCharacters");
        }

        void ServerPropertyChanged(object sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            if (e.PropertyName == "ServerSelected" || e.PropertyName == "ChosenCharacter")
            {
                OnPropertyChanged("AccountSummary");
            }
            if (e.PropertyName == "ServerSelected" || e.PropertyName == "VisibilitySetting")
            {
                OnPropertyChanged("SelectedServers");
            }
            if (e.PropertyName == "VisibilitySetting")
            {
                OnPropertyChanged("VisibleServers");
            }
        }

        //private string _name = "Unspecified";
        private readonly ObservableCollection<Server> _servers = new ObservableCollection<Server>();
        private readonly Dictionary<string, string> _properties = new Dictionary<string, string>();

        public ObservableCollection<Server> Servers
        {
            get { return _servers; }
        }
        public List<Server> ActivatedServers
        {
            get { return _servers.Where(x => x.ServerSelected).ToList(); }
        }
        public ObservableCollection<Server> VisibleServers
        {
            get { return new ObservableCollection<Server>(_servers.Where(x => Visible(x))); }
        }
        public ObservableCollection<Server> SelectedServers
        {
            get { return new ObservableCollection<Server>(_servers.Where(x => x.ServerSelected && Visible(x))); }
        }
        private static bool Visible(Server server) { return server.VisibilitySetting == ServerModel.VisibilityEnum.Visible; }

        public string AccountSummary
        {
            get
            {
                var serverInfos = new List<string>();
                foreach (var server in SelectedServers)
                {
                    serverInfos.Add(server.StatusSummary);
                }
                string text = DisplayName;
                if (serverInfos.Any())
                {
                    text += ": " + string.Join(", ", serverInfos);
                }
                return text;
            }
        }
        public string GetPropertyByName(string key) { return GetPropertyValue(key); }
        private string GetPropertyValue(string key)
        {
            if (_properties.ContainsKey(key))
            {
                return _properties[key];
            }
            else
            {
                return null;
            }
        }
        public void SetPropertyByName(string key, string value) { SetPropertyValue(key, value); }
        private void SetPropertyValue(string key, string value)
        {
            if (!_properties.ContainsKey(key) || _properties[key] != value)
            {
                _properties[key] = value;
                //OnPropertyChanged(key);
            }
        }
        internal void ApplySavedProperties(UserAccount edited)
        {
            foreach (var pair in edited.GetAllProperties())
                SetPropertyValue(pair.Key, pair.Value);
            ProtectPassword = edited.ProtectPassword;
            // The profile may be locked, so the live row cannot rely on a
            // subsequent reload to refresh its display name and other bindings.
            OnPropertyChanged(string.Empty);
        }
        public IDictionary<string, string> GetAllProperties() { return _properties; }

        public string Name { get { return GetPropertyValue("Name"); } set { SetPropertyValue("Name", value); } }
        public bool ProtectPassword { get; set; }
        public string Password { get { return GetPropertyValue("Password"); } set { SetPropertyValue("Password", value); } }
        public string CustomLaunchPath { get { return GetPropertyValue("LaunchPath"); } }
        public string CustomPreferencePath { get { return GetPropertyValue("PreferencePath"); } }
        public string Alias { get { return GetPropertyValue("Alias"); } set { SetPropertyValue("Alias", value); } }
        public string Priority { get { return GetPropertyValue("Priority"); } set { SetPropertyValue("Priority", value); } }
        public string DisplayName
        {
            get
            {
                if (!string.IsNullOrEmpty(Alias))
                {
                    return Alias;
                }
                else
                {
                    return Name;
                }
            }
        }

        private bool isAccountLaunchable = false;
        public bool AccountLaunchable
        {
            get
            {
                return isAccountLaunchable;
            }
            set
            {
                if (isAccountLaunchable != value)
                {
                    isAccountLaunchable = value;
                    OnPropertyChanged("AccountLaunchable");
                }

            }
        }
        public string ZoneId { get; private set; }
        public event PropertyChangedEventHandler PropertyChanged;
        protected virtual void OnPropertyChanged([CallerMemberName] string propertyName = null)
        {
            PropertyChanged.Raise(this, propertyName);
        }
    }
}
