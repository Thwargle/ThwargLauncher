using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Security.Cryptography;

namespace ThwargLauncher
{
    class AccountParser
    {
        public static string AccountFilePath = Path.Combine(Configuration.AppFolder, "Accounts.txt");
        public static string OldAccountFilePath = Path.Combine(Configuration.OldAppFolder, "Accounts.txt");
        private const string HeaderComment = @"# Name=xxx,Password=xxx,LaunchPath=c:\xxx,PreferencePath=c:\xxx,Alias=xxx";

        public readonly List<int> UnreadableLines = new List<int>();
        public string SourcePath { get; private set; }

        // Empty means the file was absent. A revision belongs to the rows loaded
        // into the window, even if the user opens the editor much later.
        internal string Revision { get; private set; } = "";

        private static string Fingerprint(Stream stream)
        {
            using (var hash = SHA256.Create())
                return Convert.ToBase64String(hash.ComputeHash(stream));
        }

        internal static string CurrentRevision()
        {
            try
            {
                using (var file = File.OpenRead(AccountFilePath)) return Fingerprint(file);
            }
            catch (FileNotFoundException) { return ""; }
        }

        public List<UserAccount> ReadOrMigrateAccounts(string oldUsersFilePath)
        {
            UnreadableLines.Clear();
            Revision = "";
            var charBook = ThwargFilter.CharacterBook.ReadCharacters();
            var acctList = new List<UserAccount>();
            if (File.Exists(AccountFilePath))
            {
                using (var file = File.OpenRead(AccountFilePath))
                {
                    Revision = Fingerprint(file);
                    acctList = ReadAccounts(charBook, AccountFilePath);
                }
            }
            else if (File.Exists(OldAccountFilePath))
            {
                acctList = ReadAccounts(charBook, OldAccountFilePath);
                if (UnreadableLines.Count == 0) WriteAccounts(acctList);
            }
            else if (File.Exists(oldUsersFilePath))
            {
                acctList = ReadOldUserNames(charBook, oldUsersFilePath);
                if (UnreadableLines.Count == 0) WriteAccounts(acctList);
            }
            else
            {
                // Never truncate a file created by another launcher during startup.
                using (var file = File.Open(AccountFilePath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
                    Revision = Fingerprint(file);
            }
            return acctList;
        }

        private List<UserAccount> ReadAccounts(ThwargFilter.CharacterBook characterMgr, string accountFilepath, bool validateOnly = false)
        {
            var acctList = new List<UserAccount>();
            SourcePath = accountFilepath;
            bool versionFound = false;
            int lineNumber = 0;
            foreach (var line in File.ReadLines(accountFilepath))
            {
                ++lineNumber;
                if (line.StartsWith("#") || line.StartsWith("'") || string.IsNullOrWhiteSpace(line)) continue;
                if (!versionFound)
                {
                    if (line.TrimEnd() != "Version=2" && !line.StartsWith("Version=2.")) throw new InvalidDataException("Expected account file version 2.");
                    versionFound = true;
                    continue;
                }
                try
                {
                    var fields = ParseLineIntoAttributeSet(line);
                    if (fields == null || !fields.ContainsKey("Name") || string.IsNullOrWhiteSpace(fields["Name"]) ||
                        !fields.ContainsKey("Password"))
                        throw new InvalidDataException();
                    bool protect = false;
                    string protectedPassword;
                    if (fields.TryGetValue("WindowsPassword", out protectedPassword))
                    {
                        if (fields["Password"].Length == 0)
                        {
                            fields["Password"] = SavedPassword.Unprotect(protectedPassword);
                            protect = true;
                        }
                        fields.Remove("WindowsPassword");
                    }
                    if (validateOnly) continue;
                    var user = new UserAccount(fields["Name"]) { ProtectPassword = protect };
                    user.LoadAllProperties(characterMgr, fields);
                    acctList.Add(user);
                }
                catch (Exception ex) when (ex is FormatException || ex is InvalidDataException ||
                    ex is System.Security.Cryptography.CryptographicException)
                {
                    // Report only the line number. Never log raw fields or credentials.
                    UnreadableLines.Add(lineNumber);
                }
            }
            return acctList;
        }
        private Dictionary<string, string> ParseLineIntoAttributeSet(string line)
        {
            string[] arr = line.Split(',');
            if (arr.Length < 2) { return null; }
            var nameValueSet = new Dictionary<string, string>();
            foreach (string pairstring in arr)
            {
                KeyValuePair<string, string> pair = ParseIntoPair(pairstring);
                if (string.IsNullOrEmpty(pairstring)) continue;
                if (string.IsNullOrEmpty(pair.Key) || nameValueSet.ContainsKey(pair.Key))
                    throw new InvalidDataException();
                nameValueSet.Add(pair.Key, pair.Value);
            }
            return nameValueSet;
        }

        private KeyValuePair<string, string> ParseIntoPair(string pairstring)
        {
            var pair = new KeyValuePair<string, string>();
            int index = pairstring.IndexOf('=');
            if (index == -1) { return pair; }
            if (index == 0) { return pair; }
            string key = pairstring.Substring(0, index);
            string value = "";
            if (index < pairstring.Length - 1)
            {
                value = pairstring.Substring(index + 1);
            }
            pair = new KeyValuePair<string, string>(Decode(key), Decode(value));
            return pair;

        }
        public void WriteAccounts(IEnumerable<UserAccount> acctList)
        {
            WriteAccountsIfUnchanged(acctList, Revision);
        }

        internal void WriteAccountsIfUnchanged(IEnumerable<UserAccount> acctList, string expectedRevision)
        {
            // Editors create a fresh parser and the file may have changed while
            // the dialog was open. Never replace damaged rows with a partial list.
            if (UnreadableLines.Count != 0)
                throw new InvalidDataException("Repair unreadable account records before saving.");
            var writer = new StringBuilder();
            writer.AppendLine(HeaderComment);
            writer.AppendLine("Version=2");
            foreach (var acct in acctList)
            {
                if (string.IsNullOrWhiteSpace(acct.Name) || acct.Password == null)
                    throw new InvalidDataException("Cannot save an incomplete account.");
                var fields = new Dictionary<string, string>(acct.GetAllProperties());
                if (acct.ProtectPassword)
                {
                    fields["WindowsPassword"] = SavedPassword.Protect(acct.Password);
                    fields["Password"] = "";
                }
                var values = new List<string>();
                foreach (var field in fields)
                    values.Add(Encode(field.Key) + "=" + Encode(field.Value ?? ""));
                writer.AppendLine(string.Join(",", values));
            }
            // Serialize the comparison and atomic replacement across launcher instances.
            using (File.Open(AccountFilePath + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
            {
                if (File.Exists(AccountFilePath)) ReadAccounts(null, AccountFilePath, validateOnly: true);
                if (UnreadableLines.Count != 0)
                    throw new InvalidDataException("Repair unreadable account records before saving.");
                if (CurrentRevision() != expectedRevision)
                    throw new IOException("Accounts changed on disk. Close the editor and reload accounts before trying again.");

                string contents = writer.ToString();
                ThwargFilter.AtomicFile.Write(AccountFilePath, contents, backup: true);
                using (var bytes = new MemoryStream(Encoding.UTF8.GetBytes(contents)))
                    Revision = Fingerprint(bytes);
            }
        }
        /// <summary>
        /// Text encoding that escapes commas and equals
        /// </summary>
        private string Encode(string text)
        {
            if (text.IndexOfAny(new[] { '\r', '\n' }) >= 0)
                throw new InvalidDataException("Account values cannot contain line breaks.");
            text = text.Replace("^", "^u");
            text = text.Replace(",", "^c");
            text = text.Replace("=", "^e");
            return text;
        }
        private string Decode(string text)
        {
            text = text.Replace("^e", "=");
            text = text.Replace("^c", ",");
            text = text.Replace("^u", "^");
            return text;
        }
        private List<UserAccount> ReadOldUserNames(ThwargFilter.CharacterBook charBook, string oldUsersFilePath)
        {
            var acctList = new List<UserAccount>();
            SourcePath = oldUsersFilePath;
            int lineNumber = 0;
            foreach (var line in File.ReadLines(oldUsersFilePath))
            {
                ++lineNumber;
                if (string.IsNullOrWhiteSpace(line) || line.StartsWith("#") || line.StartsWith("'")) continue;
                var arr = line.Split(new[] { ',' }, 2);
                if (arr.Length != 2 || string.IsNullOrWhiteSpace(arr[0]))
                {
                    UnreadableLines.Add(lineNumber);
                    continue;
                }
                var user = new UserAccount(arr[0]);
                user.LoadAllProperties(charBook, new Dictionary<string, string> { { "Password", arr[1] } });
                acctList.Add(user);
            }
            return acctList;
        }
    }
}
