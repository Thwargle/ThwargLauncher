using System;
using System.Collections;
using System.IO;
using System.Linq;
using System.Reflection;

// Run in a separate x86 process before and after an MSI transaction. Load the
// actual installed binaries without starting WPF, Decal or any game clients.
class UpgradeData
{
    static Assembly launcher;
    static object New(string type, params object[] args)
    {
        return Activator.CreateInstance(launcher.GetType("ThwargLauncher." + type, true), args);
    }
    static object Call(object target, string name, params object[] args)
    {
        return target.GetType().GetMethod(name).Invoke(target, args);
    }
    static void Require(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    [STAThread]
    static int Main(string[] args)
    {
        try
        {
            string folder = args[0], data = args[1], version = args[2];
            bool create = args[3] == "create";
            if (args[3] == "hold")
            {
                using (var held = File.OpenRead(Path.Combine(folder, "ThwargFilter.dll")))
                {
                    File.WriteAllText(Path.Combine(data, "ready"), "holding");
                    for (int i = 0; i < 600 && !File.Exists(Path.Combine(data, "release")); ++i)
                        System.Threading.Thread.Sleep(100);
                }
                return 0;
            }
            Directory.CreateDirectory(data);
            Environment.SetEnvironmentVariable("APPDATA", data);
            var filter = Assembly.LoadFrom(Path.Combine(folder, "ThwargFilter.dll"));
            launcher = Assembly.LoadFrom(Path.Combine(folder, "ThwargLauncher.exe"));
            Require(launcher.GetName().Version.ToString() == version &&
                (version == "7.4.0.0" || filter.GetName().Version.ToString() == version),
                "Mismatched launcher or filter");
            Console.WriteLine("Loading ThwargFilter " + filter.GetName().Version);
            Require(filter.GetCustomAttributes(typeof(System.Runtime.InteropServices.GuidAttribute), false)
                .Cast<System.Runtime.InteropServices.GuidAttribute>().Single().Value.ToUpperInvariant() ==
                "5C60E9C9-6F53-40EB-B2BE-5E67D76414B9", "Decal GUID changed");
            var locations = filter.GetType("ThwargFilter.FileLocations", true);
            bool legacy = version == "7.4.0.0";
            // 7.4 resolves AppFolder directly from Windows. Call its serializers
            // with explicit test paths so the real roaming profile is never opened.
            if (!legacy)
            {
                locations.GetProperty("AppFolder").SetValue(null, data, null);
                locations.GetMethod("EnsureAllDataFoldersExist").Invoke(null, null);
            }
            Directory.CreateDirectory(Path.Combine(data, "Profiles"));
            string profileFile = Path.Combine(data, "Profiles", "Existing.txt");
            var parser = New("AccountParser");
            parser.GetType().GetField("AccountFilePath").SetValue(null, Path.Combine(data, "Accounts.txt"));
            parser.GetType().GetField("OldAccountFilePath").SetValue(null, Path.Combine(data, "Missing.txt"));
            var manager = New("ProfileManager");
            const string password = " two words,=^ ";
            const string path = @"C:\Example Game\client.exe";
            if (create)
            {
                var account = New("UserAccount", "Example", password);
                Call(account, "SetPropertyByName", "LaunchPath", path);
                var accounts = Array.CreateInstance(account.GetType(), 1);
                accounts.SetValue(account, 0);
                Call(parser, "WriteAccounts", (object)accounts);
                var profile = New("Profile");
                profile.GetType().GetProperty("Name").SetValue(profile, "Existing", null);
                Call(profile, "StoreAccountState", "Example", true);
                dynamic setting = New("CharacterSetting");
                setting.AccountName = "Example";
                setting.ServerName = "Realm";
                setting.ChosenCharacter = "First Character";
                setting.Active = true;
                Call(profile, "StoreCharacterSetting", (object)setting);
                File.WriteAllText(profileFile, (string)Call(profile, "StoreToSerialized"));
            }
            var list = (IList)(legacy ? parser.GetType().GetMethod("ReadAccounts", BindingFlags.NonPublic | BindingFlags.Instance)
                .Invoke(parser, new object[] {Activator.CreateInstance(filter.GetType("ThwargFilter.CharacterBook", true), true),
                    Path.Combine(data, "Accounts.txt")}) : Call(parser, "ReadOrMigrateAccounts", (object)null));
            Require(list.Count == 1, "Account count");
            dynamic login = list[0];
            Require(login.Password == password && login.Name == "Example" && login.CustomLaunchPath == path, "Lost account data");
            var saved = legacy ? New("Profile") : Call(manager, "Load", "Existing");
            if (legacy) Call(saved, "LoadFromSerialized", File.ReadAllText(profileFile));
            dynamic selected = Call(saved, "RetrieveCharacterSetting", "Example", "Realm");
            Require((bool)Call(saved, "RetrieveAccountState", "Example") && selected.Active &&
                selected.ChosenCharacter == "First Character", "Lost profile data");
            Console.WriteLine("Verified {0} account, exact password, custom path, active profile, character and filter GUID.", version);
            return 0;
        }
        catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
    }
}
