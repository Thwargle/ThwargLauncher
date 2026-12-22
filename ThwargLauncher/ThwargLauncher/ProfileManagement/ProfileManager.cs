using System;
using System.Collections.Generic;
using System.IO;

namespace ThwargLauncher
{
    /// <summary>
    /// Class which handles actually reading and writing profile (json) string to & from disk
    /// </summary>
    class ProfileManager
    {
        public void EnsureProfileFolderExists()
        {
            GetProfileFolder(); // creates folder if needed
        }
        internal sealed class ConflictException : IOException
        {
            internal ConflictException(string name) : base("Profile " + name + " changed on disk. Reload it before saving.") { }
        }

        // A single short-lived lock also covers renames across two filenames.
        private FileStream LockProfiles()
        {
            string path = Path.Combine(GetProfileFolder(), "profiles.lock");
            for (int attempt = 0; ; ++attempt)
            {
                try { return File.Open(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
                catch (IOException ex) when ((ex.HResult & 0xffff) == 32 && attempt < 10)
                {
                    System.Threading.Thread.Sleep(25);
                }
            }
        }

        private static void CheckSnapshot(Profile profile, string path)
        {
            string contents;
            try { contents = File.ReadAllText(path); }
            catch (FileNotFoundException) { contents = null; }
            if (profile.SavedContents != contents) throw new ConflictException(profile.Name);
        }

        public void Save(Profile profile)
        {
            string path = GetProfileFilePath(profile.Name);
            using (LockProfiles())
            {
                CheckSnapshot(profile, path);
                string contents = profile.StoreToSerialized();
                ThwargFilter.AtomicFile.Write(path, contents, backup: true);
                profile.SavedContents = contents;
            }
        }

        internal Profile SaveRecoveryCopy(Profile profile)
        {
            var copy = new Profile();
            copy.LoadFromSerialized(profile.StoreToSerialized());
            copy.Name = "Recovered " + DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N").Substring(0, 6);
            Save(copy);
            return copy;
        }
        public Profile Load(string profileName)
        {
            string filepath = GetProfileFilePath(profileName);
            if (!File.Exists(filepath)) { return null; }
            var profile = new Profile();
            using (StreamReader stream = new StreamReader(filepath))
            {
                string contents = stream.ReadToEnd();
                profile.LoadFromSerialized(contents);
                profile.SavedContents = contents;
            }
            profile.Name = profileName;
            return profile;
        }
        public void CreateProfileIfDoesNotExist(string profileName)
        {
            string filepath = GetProfileFilePath(profileName);
            if (!File.Exists(filepath))
            {
                try { Save(new Profile { Name = profileName }); }
                catch (ConflictException) { } // Another instance created it first.
            }
        }
        public Profile CreateNewProfile()
        {
            var newProfile = new Profile();

            int index = 1;
            while (true)
            {
                newProfile.Name = String.Format("Default{0}", index);
                if(!File.Exists(GetProfileFilePath(newProfile.Name)))
                {
                    Save(newProfile);
                    return newProfile;
                }
                index++;
            }
        }
        public bool RenameProfile(Profile profile, string newName)
        {
            if (string.Equals(profile.Name, newName, StringComparison.OrdinalIgnoreCase)) return false;
            string oldPath = GetProfileFilePath(profile.Name);
            string newPath = GetProfileFilePath(newName);
            using (LockProfiles())
            {
                CheckSnapshot(profile, oldPath);
                if (!File.Exists(oldPath) || File.Exists(newPath)) return false;
                // Load uses the filename as the canonical name. Keep the exact
                // contents and revision intact until the next successful save.
                File.Move(oldPath, newPath);
                profile.Name = newName;
                return true;
            }
        }
        public Profile GetNextProfile(string profileName)
        {
            var allProfiles = GetAllProfiles();
            if (allProfiles.Count < 2) { return null; }
            int index = allProfiles.FindIndex(i => i.Name == profileName);
            ++index;
            index = (index%allProfiles.Count);
            return allProfiles[index];
        }
        public Profile GetPrevProfile(string profileName)
        {
            var allProfiles = GetAllProfiles();
            if (allProfiles.Count < 2) { return null; }
            int index = allProfiles.FindIndex(i => i.Name == profileName);
            --index;
            if (index < 0) { index += allProfiles.Count; }
            index = (index % allProfiles.Count);
            return allProfiles[index];
        }
        public List<Profile> GetAllProfiles(bool requireAll = false)
        {
            var allProfiles = new List<Profile>();
            string profilesFolder = GetProfileFolder();
            DirectoryInfo dir = new DirectoryInfo(profilesFolder);
            var badProfiles = new List<string>();
            foreach (var fileInfo in dir.EnumerateFiles("*.txt"))
            {
                string profileName = Path.GetFileNameWithoutExtension(fileInfo.Name);
                try
                {
                    Profile profile = this.Load(profileName);
                    allProfiles.Add(profile);
                }
                catch
                {
                    if (requireAll) throw;
                    badProfiles.Add(profileName);
                }
            }
            if (badProfiles.Count > 0)
            {
                string msg = string.Format(
                    "{0} unloadable profiles found: \r\n{1}",
                    badProfiles.Count,
                    string.Join(", ", badProfiles));
                msg += "\r\nDelete unloadable profile(s)?";
                string caption = string.Format("Profile errors: {0}", badProfiles.Count);
                var choice = System.Windows.MessageBox.Show(msg, caption, System.Windows.MessageBoxButton.YesNo);
                if (choice == System.Windows.MessageBoxResult.Yes)
                {
                    DeleteProfiles(badProfiles);
                }
            }
            allProfiles.Sort((x, y) => string.Compare(x.Name, y.Name, StringComparison.CurrentCulture));
            return allProfiles;
        }
        private void DeleteProfiles(List<string> profileNameList)
        {
            foreach (string profileName in profileNameList)
            {
                try
                {
                    DeleteProfile(profileName);
                }
                catch
                {
                }
            }
        }
        public void DeleteProfile(string profileName)
        {
            string filepath = GetProfileFilePath(profileName);
            using (LockProfiles()) File.Delete(filepath);
        }
        private string GetProfileFilePath(string profileName)
        {
            foreach (char ch in Path.GetInvalidFileNameChars())
            {
                if (profileName.Contains(Char.ToString(ch)))
                {
                    throw new Exception(string.Format(
                        "Invalid character '{0}' in profile name '{1}'",
                        ch, profileName));
                }
            }
            string profilesFolder = GetProfileFolder();
            string filename = string.Format("{0}.txt", profileName);
            string filepath = Path.Combine(profilesFolder, filename);
            return filepath;
        }
        /// <summary>
        /// Returns path to the folder where we store profiles
        /// creates it if it doesn't yet exist
        /// </summary>
        /// <returns></returns>
        private string GetProfileFolder()
        {
            string profilesFolder = Path.Combine(Configuration.AppFolder, "Profiles");
            if (!Directory.Exists(profilesFolder))
            {
                Directory.CreateDirectory(profilesFolder);
            }
            return profilesFolder;
        }
    }
}
