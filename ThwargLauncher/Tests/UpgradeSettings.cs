using System;
using System.Configuration;
using System.Diagnostics;
using System.IO;
using System.Reflection;

[assembly: AssemblyCompany("ThwargSettingsProbe")]
[assembly: AssemblyProduct("ThwargSettingsProbe")]
#if LEGACY
[assembly: AssemblyVersion("7.4.0.0")]
#endif

// Compile twice at one unique test path so the real LocalFileSettingsProvider
// finds the prior version. The launcher itself is never used as the entry point.
class UpgradeSettings
{
    const string Password = " synthetic  test password ";
    const string GamePath = @"C:\Test Game\client.exe";

    static int Main(string[] args)
    {
        try
        {
            var assembly = Assembly.LoadFrom(Path.Combine(args[0], "ThwargLauncher.exe"));
            if (args[1] == "install") return RunInstaller(assembly, args[2], args[3]);
            var version = Assembly.GetExecutingAssembly().GetName().Version;
            if (assembly.GetName().Version != version) throw new Exception("Unexpected fixture version.");
            string file = ConfigurationManager.OpenExeConfiguration(ConfigurationUserLevel.PerUserRoamingAndLocal).FilePath;
            string directory = Path.GetDirectoryName(file);
            string parent = Path.GetDirectoryName(directory);
            string prefix = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "ThwargSettingsProbe", "ThwargSettingsProbe.exe_Url_");
            if (!parent.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
                Path.GetFileName(directory) != version.ToString() || File.Exists(file))
                throw new Exception("Settings fixture is not isolated at " + file);
            var type = assembly.GetType("ThwargLauncher.Properties.Settings", true);
            var settings = (ApplicationSettingsBase)type.GetProperty("Default").GetValue(null, null);
#if LEGACY
            if (Directory.Exists(parent)) throw new Exception("Use a fresh settings directory.");
            settings["LastUsedSimpleLaunch"] = false;
            settings["LastProfileName"] = "Existing";
            settings["ACLocation"] = GamePath;
            settings["SimpleLaunch_Username"] = "Example";
            settings["SimpleLaunch_Password"] = Password;
            settings["NeedsUpgrade"] = false;
            settings.Save();
            if (!File.ReadAllText(file).Contains(Password)) throw new Exception("Legacy settings were not saved.");
#else
            string old = Path.Combine(parent, "7.4.0.0", "user.config");
            string before = File.ReadAllText(old);
            if (!before.Contains(Password)) throw new Exception("Missing synthetic 7.4 settings.");
            try
            {
                const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;
                assembly.GetType("PersistenceHelper.SettingsFactory", true).GetMethod("Get", flags)
                    .Invoke(null, new object[] { Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "TestLayout.xml") });
                var upgrade = assembly.GetType("ThwargLauncher.AppCoordinator", true).GetMethod("UpgradeSettings", flags);
                settings.SettingsSaving += (sender, e) =>
                {
                    if (File.Exists(file) && File.ReadAllText(file).Contains(Password))
                        throw new Exception("The settings provider copied plaintext before the final save.");
                };
                upgrade.Invoke(null, new object[] { settings });
                settings.Reload();
                var secret = (string)settings["SimpleLaunch_WindowsPassword"];
                var clear = assembly.GetType("ThwargLauncher.SavedPassword", true).GetMethod("Unprotect", flags);
                if ((bool)settings["NeedsUpgrade"] || (bool)settings["LastUsedSimpleLaunch"] ||
                    (string)settings["ACLocation"] != GamePath || (string)settings["LastProfileName"] != "Existing" ||
                    (string)settings["SimpleLaunch_Username"] != "Example" || File.ReadAllText(file).Contains(Password) ||
                    !String.IsNullOrEmpty((string)settings["SimpleLaunch_Password"]) ||
                    String.IsNullOrEmpty(secret) || (string)clear.Invoke(null, new object[] {secret}) != Password ||
                    File.ReadAllText(old) != before)
                    throw new Exception("Saved login or Advanced View settings did not migrate correctly.");
                Console.WriteLine("7.4 user.config migrated in Advanced View with the exact Windows-protected login.");
            }
            finally
            {
                foreach (var path in new[] {old, file})
                {
                    if (File.Exists(path)) File.Delete(path);
                    if (Directory.Exists(Path.GetDirectoryName(path))) Directory.Delete(Path.GetDirectoryName(path));
                }
                Directory.Delete(parent);
            }
#endif
            return 0;
        }
        catch (Exception e) { Console.Error.WriteLine(e); return 1; }
    }

    // Test-Upgrade.ps1 checks the per-user identities before invoking this code.
    static int RunInstaller(Assembly assembly, string package, string log)
    {
        var start = assembly.GetType("ThwargLauncher.InstallerProcess", true)
            .GetMethod("Start", BindingFlags.Static | BindingFlags.NonPublic);
        string args = "/i \"" + package + "\" /qn /norestart /l*v \"" + log + "\"";
        int pid;
        using (var locked = File.Open(package, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Inheritable))
            pid = (int)start.Invoke(null, new object[] {Path.Combine(Environment.SystemDirectory, "msiexec.exe"), args, locked});
        using (var process = Process.GetProcessById(pid))
        {
            // Pin the process handle before it exits. GetProcessById opens it lazily.
            var handle = process.Handle;
            process.WaitForExit();
            return process.ExitCode;
        }
    }
}
