using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;

namespace ThwargLauncher.AccountManagement
{
    class AccountEditorViewModel
    {
        private readonly ObservableCollection<EditableAccountViewModel> _accountViewModels = new ObservableCollection<EditableAccountViewModel>();
        private readonly AccountManager _manager;
        private readonly HashSet<UserAccount> _originalRows;
        private readonly string _revision;
        public int DeletedCount { get { return _originalRows.Count - AllAccounts.Count; } }
        public ObservableCollection<EditableAccountViewModel> AllAccounts { get { return _accountViewModels; } }
        public AccountEditorViewModel(IEnumerable<UserAccount> accounts, string revision = null)
        {
            var rows = accounts.ToList();
            _originalRows = new HashSet<UserAccount>(rows);
            _manager = rows.FirstOrDefault()?.Owner;
            _revision = revision ?? _manager?.AccountRevision ?? AccountParser.CurrentRevision();
            foreach (var account in rows)
                _accountViewModels.Add(new EditableAccountViewModel(account));
        }
        public void StoreToDisk()
        {
            if (_manager != null && !_originalRows.SetEquals(_manager.UserAccounts))
                throw new InvalidOperationException("The account list changed. Reopen the editor before saving.");
            AccountParser parser = new AccountParser();
            if (AllAccounts.GroupBy(a => a.Name).Any(group => group.Count() > 1))
                throw new InvalidOperationException("Account names must be unique.");
            foreach (var row in AllAccounts)
            {
                if (row.PasswordChanged && !ClientArguments.CanRepresent(row.Password))
                    throw new InvalidOperationException("Passwords cannot contain double quotes or line breaks.");
            }
            parser.WriteAccountsIfUnchanged(AllAccounts.Select(row => row.Account), _revision);
            // The next profile save can fail. Publish the complete successful edit
            // immediately, while keeping the surviving rows' selection state.
            foreach (var row in AllAccounts) row.Commit();
            _manager?.AcceptEdits(AllAccounts.Select(row => row.Original), parser.Revision);
        }
    }
}
