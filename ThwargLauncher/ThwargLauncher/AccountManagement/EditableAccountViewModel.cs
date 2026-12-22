using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace ThwargLauncher.AccountManagement
{
    public class EditableAccountViewModel
    {
        private readonly UserAccount _account;
        private readonly UserAccount _original;
        private readonly string _originalPassword;
        internal bool PasswordChanged { get { return Password != _originalPassword; } }
        public EditableAccountViewModel(UserAccount account)
        {
            _original = account;
            _originalPassword = account.Password;
            _account = new UserAccount(account.Name) { ProtectPassword = account.ProtectPassword };
            foreach (var pair in account.GetAllProperties())
                _account.SetPropertyByName(pair.Key, pair.Value);
        }

        internal UserAccount Original => _original;
        internal void Commit() { _original.ApplySavedProperties(_account); }

        internal UserAccount Account { get { return _account; } }
        public string Password
        {
            get { return _account.Password; }
            set { _account.Password = value; }
        }

        public bool ProtectPassword
        {
            get { return _account.ProtectPassword; }
            set { _account.ProtectPassword = value; }
        }

        public string Name
        {
            get { return _account.Name; }
            set { _account.Name = value; }
        }
        public string Alias
        {
            get { return _account.Alias; }
            set { _account.Alias = value; }
        }
        public string Priority
        {
            get { return GetStringProperty("Priority"); }
            set { SetStringProperty("Priority", value); }
        }
        
        private string GetStringProperty(string key)
        {
            return _account.GetPropertyByName(key);
        }
        private void SetStringProperty(string key, string value)
        {
            _account.SetPropertyByName(key, value);
        }
        private bool IsServerEnabled(string serverName)
        {
            return _account.IsServerEnabled(serverName);
        }
        private void SetServerEnabled(string serverName, bool value)
        {
            _account.SetServerEnabled(serverName, value);
        }
    }
}
