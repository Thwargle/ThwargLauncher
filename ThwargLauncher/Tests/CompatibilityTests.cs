using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Text;
using System.Windows;
using System.Xml.Linq;
using ThwargFilter;
using ThwargFilter.Channels;
using ThwargLauncher;
using ThwargLauncher.AccountManagement;
using ThwargLauncher.GameManagement;
using Settings = ThwargLauncher.Properties.Settings;

partial class RegressionTests
{
    private class ReleaseServer : HttpMessageHandler
    {
        internal byte[] Feed;
        internal byte[] Package;
        internal string Filename;
        internal bool Redirect;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            string url = request.RequestUri.AbsoluteUri;
            if (url != UpdateService.BaseUrl + Filename && url != UpdateService.BaseUrl + "stable.json")
                throw new Exception("Unexpected download address");
            var result = new HttpResponseMessage(Redirect ? System.Net.HttpStatusCode.Redirect : System.Net.HttpStatusCode.OK);
            result.Content = new ByteArrayContent(url.EndsWith("stable.json") ? Feed : Package);
            return Task.FromResult(result);
        }
    }

    static void TestRelease(string folder)
    {
        using (var signer = UpdateService.Publisher())
        {
            Check(signer != null && !signer.HasPrivateKey, "release contains only the public update verification certificate");
            var bytes = File.ReadAllBytes(Path.Combine(folder, "stable.json"));
            var old = new Version("7.4.0.0");
            var manifest = UpdateService.VerifyManifest(bytes, signer, old);
            var installed = typeof(MainWindow).Assembly.GetName().Version;
            Check(manifest.Version == installed.ToString(4) && manifest.Notes.Length > 0, "signed version and notes");
            Check(UpdateService.VerifyManifest(bytes, signer, installed) == null, "current release stays current");
            Check(UpdateService.VerifyManifest(bytes, signer, new Version(255,255,65534,0)) == null, "ignore older releases");
            var package = File.ReadAllBytes(Path.Combine(folder, manifest.Filename));
            UpdateService.VerifyPackage(new MemoryStream(package), manifest);
            var service = new ReleaseServer { Feed = bytes, Package = package, Filename = manifest.Filename };
            bool failed = false;
            using (var http = new HttpClient(service))
            {
                var update = UpdateService.CheckAsync(signer, CancellationToken.None, http, old).GetAwaiter().GetResult();
                string saved = UpdateService.DownloadAsync(update, null, CancellationToken.None, http, root).GetAwaiter().GetResult();
                Check(File.ReadAllBytes(saved).SequenceEqual(package), "downloaded the authenticated MSI over the normal client path");
                TestHandoff(saved, update);
                service.Redirect = true;
                try { UpdateService.CheckAsync(signer, CancellationToken.None, http, old).GetAwaiter().GetResult(); }
                catch (InvalidDataException) { failed = true; }
                Check(failed, "reject a redirect from the update service");
                service.Redirect = false;
                failed = false;
                service.Package = new byte[40];
                try { UpdateService.DownloadAsync(update, null, CancellationToken.None, http, root).GetAwaiter().GetResult(); }
                catch (InvalidDataException) { failed = true; }
                Check(failed && !Directory.EnumerateFiles(root, "*.part", SearchOption.AllDirectories).Any(),
                    "reject incomplete downloads and remove partial files");
            }
            failed = false;
            package[package.Length / 2] ^= 1;
            try { UpdateService.VerifyPackage(new MemoryStream(package), manifest); }
            catch (InvalidDataException) { failed = true; }
            Check(failed, "reject modified installer");
            failed = false;
            try { UpdateService.VerifyPackage(new MemoryStream(new byte[0]), manifest); }
            catch (InvalidDataException) { failed = true; }
            Check(failed, "reject truncated installer");
            // Even an intact, correctly signed feed must fail under a different pinned key.
            using (var other = new RSACng(signer.PublicKey.Key.KeySize))
            {
                var request = new CertificateRequest("CN=Unrelated test signer", other, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
                using (var unrelated = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(1)))
                {
                    failed = false;
                    try { UpdateService.VerifyManifest(bytes, unrelated, old); }
                    catch (InvalidDataException) { failed = true; }
                    Check(failed, "reject an otherwise valid release signed by a different key");
                }
            }
            foreach (var field in new[] {"payload", "signature"})
            {
                var marker = "\"" + field + "\":\"";
                int offset = Encoding.UTF8.GetString(bytes).IndexOf(marker, StringComparison.Ordinal) + marker.Length;
                var modified = (byte[])bytes.Clone();
                modified[offset] = (byte)(modified[offset] == 'B' ? 'A' : 'B');
                failed = false;
                try { UpdateService.VerifyManifest(modified, signer, old); }
                catch (InvalidDataException) { failed = true; }
                Check(failed, "reject altered " + field);
            }
            var legacy = File.ReadAllLines(Path.Combine(folder, "updates.txt"));
            Check(legacy[0] == ";aiu;" && legacy.Contains("Version = " + manifest.Version) &&
                legacy.Contains("SHA256 = " + manifest.Sha256) && legacy.Contains("Size = " + manifest.Size) &&
                legacy.Contains("ServerFileName = " + manifest.Filename), "legacy and new feeds match the same installer");
        }
        Console.WriteLine("Release signature, downgrade protection and package integrity passed");
    }

    static void TestReloadAndChooser()
    {
        var warnings = new List<string>();
        var map = new GameSessionMap();
        var config = new Configurator();
        var monitor = new GameMonitor(map, config);
        var accounts = new AccountManager(monitor, warnings.Add);
        var vm = new MainWindowViewModel(accounts, map, config);
        string source = AccountParser.AccountFilePath;
        string valid = "Version=2\r\nName=user,Password= kept space \r\n";
        File.WriteAllText(source, valid);
        vm.ReloadAccounts(null);
        Settings.Default.LastProfileName = "Example";
        vm.LoadMostRecentProfile();
        ServerManager.ServerList.Single().VisibilitySetting = ServerModel.VisibilityEnum.Visible;
        Check(MainWindow.BuildLaunchList(vm, monitor, map).GetLaunchList().Single().Password == " kept space ",
            "queue gets the exact saved password");
        TestClientRecovery(vm, monitor, map);
        var profiles = new ProfileManager();
        var path = Path.Combine(root, "Profiles", "Example.txt");
        var original = File.ReadAllBytes(path);
        Check(vm.CanLaunchProfile && accounts.UserAccounts.Single().AccountLaunchable, "load existing profile");
        vm.ReloadAccounts(null);
        using (File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            vm.LoadMostRecentProfile();
        var row = accounts.UserAccounts.Single();
        Check(!vm.CanLaunchProfile && warnings.Count == 1 && row.AccountLaunchable &&
            row.Servers.Single().ServerSelected && row.Servers.Single().ChosenCharacter == "Test Character",
            "locked profile keeps existing selections on replacement rows");
        Check(MainWindow.BuildLaunchList(vm, monitor, map).GetLaunchItemCount() == 0, "queue blocked on profile error");
        row.AccountLaunchable = false;
        vm.SaveCurrentProfile();
        Check(original.SequenceEqual(File.ReadAllBytes(path)), "failed read blocks later save");
        vm.LoadMostRecentProfile();
        Check(vm.CanLaunchProfile && row.AccountLaunchable, "profile recovers after retry");
        row.AccountLaunchable = false;
        bool refused = false;
        using (File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            try { vm.WindowClosing(true); }
            catch (IOException) { refused = true; }
        }
        Check(refused && vm.CanLaunchProfile && !row.AccountLaunchable && original.SequenceEqual(File.ReadAllBytes(path)),
            "locked profile stops update without losing edits or overwriting the original");
        vm.WindowClosing(true);
        Check(!profiles.Load("Example").RetrieveAccountState("user"), "retry saves pending selections after the lock clears");
        row.AccountLaunchable = true;
        vm.WindowClosing(true);
        original = File.ReadAllBytes(path);
        using (File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            vm.SaveCurrentProfile();
        Check(!vm.CanLaunchProfile && original.SequenceEqual(File.ReadAllBytes(path)), "failed pre-reload save");
        vm.LoadMostRecentProfile();
        original = File.ReadAllBytes(path);
        row.AccountLaunchable = false;
        row.Servers.Single().ChosenCharacter = "Pending";
        using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            vm.ReloadCurrentProfile();
            vm.ReloadAccounts(null);
            vm.LoadMostRecentProfile();
            vm.GoToNextProfile();
            vm.GotoSpecificProfile("Default");
            Check(!vm.WindowClosing() && !vm.CanLaunchProfile && vm.CurrentProfileName == "Example" &&
                Settings.Default.LastProfileName == "Example" && accounts.UserAccounts.Single() == row &&
                !row.AccountLaunchable && row.Servers.Single().ChosenCharacter == "Pending" &&
                File.ReadAllBytes(path).SequenceEqual(original), "readable locked profile retains pending edits on reload, switch and close");
        }
        vm.ReloadCurrentProfile();
        Check(vm.CanLaunchProfile && !row.AccountLaunchable && row.Servers.Single().ChosenCharacter == "Pending" &&
            profiles.Load("Example").RetrieveCharacterSetting("user", "Alias").ChosenCharacter == "Pending",
            "retry persists edits before reading");
        row.AccountLaunchable = true;
        row.Servers.Single().ChosenCharacter = "Test Character";
        vm.SaveCurrentProfile();
        var choice = new ChooseProfileViewModel(vm, new List<Profile> {profiles.Load("Example")}).AllProfiles.Single();
        choice.Description = "Edited";
        choice.Name = "Renamed";
        // Closing the dialog without choosing a profile must preserve both edits.
        vm.SaveCurrentProfile();
        var saved = profiles.Load("Renamed");
        Check(!File.Exists(path) && Settings.Default.LastProfileName == "Renamed" && saved.Description == "Edited" &&
            saved.RetrieveAccountState("user") && saved.RetrieveCharacterSetting("user", "Alias").Active &&
            saved.RetrieveCharacterSetting("user", "Alias").ChosenCharacter == "Test Character", "chooser dismissal");

        var simple = SimpleLaunchWindowViewModel.CreateViewModel(accounts);
        simple.SelectedAccount = simple.AccountList.Single();
        simple.ChooseAccount.Execute(null);
        Check(simple.AccountName == "user" && simple.Password == " kept space ", "selected simple credentials");
        string partial = "Version=2\r\nName=fresh,Password= fresh password \r\nName=broken\r\n" +
            "Name=damaged,Password=,WindowsPassword=invalid!\r\nName=badkey,Password=,WindowsPassword=AAAA\r\n";
        File.WriteAllText(source, partial);
        vm.ReloadAccounts(null);
        vm.LoadMostRecentProfile();
        Check(vm.CanLaunchProfile && !vm.CanEditAccounts && vm.KnownUserAccounts.Single().AccountName == "fresh" &&
            accounts.UserAccounts.Single().Password == " fresh password ", "reload retains only good credentials");
        Check(simple.AccountName == "" && simple.Password == "" && simple.AccountList.Single().AccountName == "fresh",
            "Simple View discards removed credentials");
        row = accounts.UserAccounts.Single();
        row.AccountLaunchable = true;
        row.Servers.Single().ServerSelected = true;
        var queued = MainWindow.BuildLaunchList(vm, monitor, map).GetLaunchList().Single();
        Check(queued.AccountName == "fresh" && queued.Password == " fresh password ", "no stale queued credentials");
        var parser = new AccountParser();
        var good = parser.ReadOrMigrateAccounts(null);
        Check(parser.UnreadableLines.SequenceEqual(new[] {3, 4, 5}), "bad record numbers");
        bool blocked = false;
        try { parser.WriteAccounts(good); }
        catch (InvalidDataException) { blocked = true; }
        Check(blocked && File.ReadAllText(source) == partial, "partial rows cannot replace original");
        blocked = false;
        try { new AccountEditorViewModel(good).StoreToDisk(); }
        catch (InvalidDataException) { blocked = true; }
        Check(blocked && File.ReadAllText(source) == partial, "fresh editor cannot rewrite partial records");
        string renamed = Path.Combine(root, "Profiles", "Renamed.txt");
        var partialProfile = File.ReadAllBytes(renamed);
        vm.SaveCurrentProfile();
        Check(File.ReadAllBytes(renamed).SequenceEqual(partialProfile), "partial account load preserves profile");
        File.WriteAllText(source, "Version=999\r\nName=bad,Password=other\r\n");
        vm.ReloadAccounts(null);
        Check(MainWindow.BuildLaunchList(vm, monitor, map).GetLaunchItemCount() == 0, "failed reload empties launch queue");
        int notices = warnings.Count;
        simple.PerformSimpleLaunch();
        Check(warnings.Count == notices + 1 && !vm.CanLaunchProfile && !vm.AccountsLoaded &&
            !vm.KnownUserAccounts.Any() && !simple.AccountList.Any(), "failed reload blocks both views");
        File.Delete(source);
        var old = AccountParser.OldAccountFilePath;
        File.WriteAllText(old, partial);
        vm.ReloadAccounts(null);
        Check(!File.Exists(source) && vm.AccountSourcePath == old && File.ReadAllText(old) == partial,
            "partial legacy migration leaves source intact");
        File.Delete(old);
        File.WriteAllText(source, valid);
        vm.ReloadAccounts(null);
        vm.LoadMostRecentProfile();
        Check(vm.CanLaunchProfile && vm.CanEditAccounts && accounts.UserAccounts.Single().AccountLaunchable,
            "successful reload restores actions");
        using (var self = Process.GetCurrentProcess())
        {
            var file = FileLocations.GetGameHeartbeatFilepath(self.Id);
            LaunchControl.RecordHeartbeatStatus(file, new HeartbeatGameStatus {
                AccountName = "user", ServerName = "Alias", IsOnline = true, CharacterName = "Test Character" });
            ServerManager.ServerList.Single().CustomLaunchPath = self.MainModule.FileName;
            monitor.SetClientPaths(accounts.UserAccounts, ServerManager.ServerList);
            Check(MainWindow.BuildLaunchList(vm, monitor, map).GetLaunchItemCount() == 0 &&
                map.GetGameSessionByProcessId(self.Id) != null, "first queue discovers existing client without a timer");
            map.Remove(map.GetGameSessionByProcessId(self.Id));
            File.Delete(file);
        }
        TestSimpleLayout(simple);
        TestAccountConflictsAndRename(vm, accounts);
        TestCommittedEdits(vm, accounts, monitor, map);
        TestConcurrentProfiles(vm, warnings);
        Console.WriteLine("Reload recovery, profile edits, partial account files and Simple View layout passed");
    }

    static void TestAccountConflictsAndRename(MainWindowViewModel vm, AccountManager accounts)
    {
        string path = AccountParser.AccountFilePath;
        var staleAccounts = accounts.UserAccounts.ToList();
        var editor = new AccountEditorViewModel(staleAccounts, vm.AccountRevision);
        editor.AllAccounts.Single().Name = "renamed";
        Check(staleAccounts.Single().Name == "user", "cancelled account edits stay staged");

        var other = new AccountParser();
        var current = other.ReadOrMigrateAccounts(null);
        current.Single().Password = " new password ";
        current.Single().ProtectPassword = true;
        current.Add(new UserAccount("second", "another"));
        other.WriteAccounts(current);
        var protectedFile = File.ReadAllBytes(path);
        bool blocked = false;
        try { editor.StoreToDisk(); }
        catch (IOException) { blocked = true; }
        Check(blocked && File.ReadAllBytes(path).SequenceEqual(protectedFile) && staleAccounts.Single().Name == "user",
            "stale rename cannot replace a valid new account or updated protected password");
        blocked = false;
        var lateEditor = new AccountEditorViewModel(staleAccounts, vm.AccountRevision);
        try { lateEditor.StoreToDisk(); }
        catch (IOException) { blocked = true; }
        Check(blocked, "editor uses the version loaded with the account list");
        blocked = false;
        try { new AccountParser().WriteAccountsIfUnchanged(staleAccounts.Concat(new[] {new UserAccount("added", "new")}), vm.AccountRevision); }
        catch (IOException) { blocked = true; }
        Check(blocked && protectedFile.SequenceEqual(File.ReadAllBytes(path)), "adding users checks the same revision");
        File.Delete(path);
        blocked = false;
        try { editor.StoreToDisk(); }
        catch (IOException) { blocked = true; }
        Check(blocked && !File.Exists(path), "stale edit does not resurrect a removed file");
        File.WriteAllBytes(path, protectedFile);
        vm.ReloadAccounts(null);
        vm.LoadMostRecentProfile();
        var fresh = new AccountEditorViewModel(accounts.UserAccounts, vm.AccountRevision);
        fresh.AllAccounts.Single(a => a.Name == "user").Name = "renamed";
        fresh.StoreToDisk();
        Check(vm.SaveCurrentProfile(), "save active profile after account rename");
        vm.ReloadAccounts(null);
        vm.LoadMostRecentProfile();
        var renamed = accounts.UserAccounts.Single(a => a.Name == "renamed");
        var profile = new ProfileManager().Load(vm.CurrentProfileName);
        Check(renamed.AccountLaunchable && renamed.Servers.Single().ServerSelected &&
            renamed.Servers.Single().ChosenCharacter == "Test Character" && renamed.ProtectPassword &&
            renamed.Password == " new password " && !profile.RetrieveAccountState("user") &&
            profile.RetrieveCharacterSetting("user", "Alias") == null && accounts.UserAccounts.Count == 2,
            "renamed account keeps profile selections and protected spaces without stale keys");
    }

    static void TestCommittedEdits(MainWindowViewModel vm, AccountManager accounts, GameMonitor monitor, GameSessionMap map)
    {
        Settings.Default.SimpleLaunch_Username = "renamed";
        Settings.Default.SimpleLaunch_WindowsPassword = SavedPassword.Protect(" separate simple password ");
        var simple = SimpleLaunchWindowViewModel.CreateViewModel(accounts);
        simple.RefreshAccounts(); // Advanced -> Simple with a remembered login and the same account name.
        simple.StoreLogin(Settings.Default);
        Check(simple.SelectedAccount == null && simple.Password == " separate simple password " &&
            SavedPassword.Unprotect(Settings.Default.SimpleLaunch_WindowsPassword) == simple.Password,
            "list refresh preserves an independent remembered Simple login");
        simple.SelectedAccount = simple.AccountList.Single(a => a.AccountName == "renamed");
        simple.ChooseAccount.Execute(null);
        Check(simple.Password == " new password ", "explicit account choice loads the saved password");
        simple.Password = " manually changed ";
        simple.RefreshAccounts();
        Check(simple.Password == " manually changed " && simple.SelectedAccount == null,
            "manual password entry breaks the link to a list selection");

        string path = Path.Combine(root, "Profiles", vm.CurrentProfileName + ".txt");
        var removed = accounts.UserAccounts.Single(a => a.Name == "second");
        removed.Servers.Single().ChosenCharacter = "Deleted character";
        Check(vm.SaveCurrentProfile(), "profile ready for compound account edit");
        var editor = vm.CreateAccountEditor();
        editor.AllAccounts.Remove(editor.AllAccounts.Single(a => a.Name == "second"));
        editor.AllAccounts.Single().Name = "second";
        editor.AllAccounts.Single().Password = " changed login ";
        using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            editor.StoreToDisk();
            Check(!vm.SaveCurrentProfile() && !vm.CanLaunchProfile, "post-edit profile failure stops launch");
            Check(accounts.UserAccounts.Single().Name == "second" && vm.KnownUserAccounts.Single().Password == " changed login " &&
                accounts.AccountRevision == AccountParser.CurrentRevision(), "all saved edits reach live rows before profile retry");
        }
        Check(vm.RetryPendingProfileSave() && vm.CanLaunchProfile && vm.RecordProfileLaunch(), "retry after account commit");
        var queued = MainWindow.BuildLaunchList(vm, monitor, map).GetLaunchList().Single();
        Check(queued.AccountName == "second" && queued.Password == " changed login " &&
            queued.CharacterSelected == "Test Character", "retry cannot queue a deleted account or stale password");
        vm.ReloadAccounts(null);
        vm.LoadMostRecentProfile();
        var survivor = accounts.UserAccounts.Single();
        Check(survivor.Name == "second" && survivor.AccountLaunchable && survivor.Servers.Single().ServerSelected &&
            survivor.Servers.Single().ChosenCharacter == "Test Character" && survivor.ProtectPassword,
            "deleting and reusing a name keeps the surviving account's selections and protection");
    }

    static void TestConcurrentProfiles(MainWindowViewModel vm, List<string> warnings)
    {
        var manager = new ProfileManager();
        var name = vm.CurrentProfileName;
        string path = Path.Combine(root, "Profiles", name + ".txt");
        var map = new GameSessionMap();
        var config = new Configurator();
        var other = new MainWindowViewModel(new AccountManager(new GameMonitor(map, config), warnings.Add), map, config);
        other.ReloadAccounts(null);
        other.LoadMostRecentProfile();
        other.KnownUserAccounts.Single().Servers.Single().ChosenCharacter = "Newer selection";
        Check(other.SaveCurrentProfile(), "second launcher saves newer profile");
        var current = File.ReadAllBytes(path);
        var backup = File.ReadAllBytes(path + ".bak");
        vm.KnownUserAccounts.Single().Servers.Single().ChosenCharacter = "Local selection";
        int notices = warnings.Count;
        bool blocked = false;
        try { vm.WindowClosing(true); }
        catch (ProfileManager.ConflictException) { blocked = true; }
        Check(blocked && warnings.Count == notices, "stale profile blocks update handoff");
        Check(!vm.SaveCurrentProfile() && vm.CurrentProfileName != name && warnings.Count == notices + 1 &&
            manager.Load(vm.CurrentProfileName).RetrieveCharacterSetting("second", "Alias").ChosenCharacter == "Local selection",
            "stale editor action stops with local changes in a separate readable profile");
        Check(vm.SaveCurrentProfile() && current.SequenceEqual(File.ReadAllBytes(path)) &&
            backup.SequenceEqual(File.ReadAllBytes(path + ".bak")), "retry cannot rotate another launcher's backup");
        Check(manager.Load(name).RetrieveCharacterSetting("second", "Alias").ChosenCharacter == "Newer selection",
            "original profile still contains the second launcher's edits");
    }

    static Rect Bounds(FrameworkElement element, FrameworkElement ancestor)
    {
        return new Rect(element.TranslatePoint(new Point(), ancestor), element.RenderSize);
    }

    static void TestSimpleLayout(SimpleLaunchWindowViewModel simple)
    {
        // Measure the real content grid without the window chrome, artwork or code-behind.
        var root = XElement.Load("SimpleLaunchWindow.xaml");
        XNamespace ns = root.GetDefaultNamespace();
        var layout = root.Element(ns + "Grid");
        layout.Descendants(ns + "ListBox.ItemTemplate").Remove();
        layout.Descendants().Attributes().Where(a => a.Name.NamespaceName == "clr-namespace:FunctionalFun.UI" ||
            new[] {"Click", "Checked", "MouseDoubleClick"}.Contains(a.Name.LocalName)).Remove();
        layout.SetAttributeValue(XNamespace.Xmlns + "x", root.GetNamespaceOfPrefix("x").NamespaceName);
        var grid = (FrameworkElement)System.Windows.Markup.XamlReader.Parse(layout.ToString());
        grid.DataContext = simple;
        var remember = (System.Windows.Controls.CheckBox)grid.FindName("chkRememberPassword");
        var browse = (System.Windows.Controls.Button)grid.FindName("btnBrowseServers");
        foreach (var size in new[] {new Size(600, 340), new Size(850, 550)})
        {
            grid.Measure(size);
            grid.Arrange(new Rect(size));
            var a = Bounds(remember, grid);
            var b = Bounds(browse, grid);
            Check(a.Width > 0 && b.Width > 0 && !a.IntersectsWith(b), "separate checkbox and Browse Servers");
            Check(remember.IsTabStop && browse.IsTabStop && remember.IsHitTestVisible && browse.IsHitTestVisible,
                "keyboard and mouse access");
        }
    }

    static void TestDiscoveryAndCooldown()
    {
        Settings.Default.LastUsedSimpleLaunch = false;
        Settings.Default.NeverKillClients = true;
        Settings.Default.ACLocation = Path.Combine(root, "missing.exe");
        var map = new GameSessionMap();
        var monitor = new GameMonitor(map, new Configurator());
        var server = new ServerModel { ServerName = "Realm" };
        var user = new UserAccount("login", "example");
        using (var self = Process.GetCurrentProcess())
        {
            var path = FileLocations.GetGameHeartbeatFilepath(self.Id);
            LaunchControl.RecordHeartbeatStatus(path, new HeartbeatGameStatus {
                AccountName = "login", ServerName = "Realm", IsOnline = true, CharacterName = "Hero" });
            monitor.DiscoverClients();
            Check(!map.GetAllGameSessions().Any(), "ignore unconfigured executable");
            foreach (bool byServer in new[] {true, false})
            {
                server.CustomLaunchPath = byServer ? self.MainModule.FileName : "";
                user.SetPropertyByName("LaunchPath", byServer ? "wrong.exe" : self.MainModule.FileName);
                monitor.SetClientPaths(new[] { user }, new[] { server });
                monitor.DiscoverClients();
                var session = map.GetGameSessionByProcessId(self.Id);
                Check(session != null && session.Confirmed && session.Recovery == null &&
                    map.StartLaunchingSession("Realm", "login") == null,
                    "discovery prevents duplicates without taking control of an existing client, by server = " + byServer);
                map.Remove(session);
                // Exercise the original heartbeat format without process start ticks.
                File.WriteAllLines(path, File.ReadAllLines(path).Where(line => !line.StartsWith("ProcessStartUtcTicks:")));
            }
            File.Delete(path);
        }
        int immediate = 0;
        monitor.GameDiedEvent += (sender, args) => ++immediate;
        foreach (bool confirmed in new[] { false, true })
        {
            var session = map.StartLaunchingSession("Realm", "login");
            var child = Process.Start(new ProcessStartInfo(Assembly.GetExecutingAssembly().Location, "--short-lifetime")
                { UseShellExecute = false, CreateNoWindow = true });
            map.BindProcess(session, child);
            session.Confirmed = confirmed;
            map.EndLaunchingSession(session);
            Check(child.WaitForExit(5000), "short-lived client exited");
            monitor.CheckExitedClients();
            Check(!map.GetAllGameSessions().Any() && immediate == (confirmed ? 1 : 0),
                "only confirmed sessions bypass cooldown");
        }
        Console.WriteLine("First discovery, custom paths, legacy heartbeat and relaunch checks passed");
    }

    static void TestServerMigration()
    {
        ServerManager.ServerList.Clear();
        ServerManager.IsLoaded = true;
        var folder = ServerManager.GetServerDataFolder();
        var store = new ServerPersister(folder);
        var known = new ServerPersister.ServerData { ServerName = "Realm", ServerId = Guid.NewGuid(),
            ConnectionString = "localhost:9000" };
        var later = new ServerPersister.ServerData { ServerName = "Missing", ServerId = Guid.NewGuid(),
            ConnectionString = "localhost:9001" };
        var names = new[] { known.ServerName, later.ServerName };
        Check(!store.ImportProfileServers(names, new[] {known}) &&
            ServerManager.ServerList.Single().ServerId == known.ServerId, "partial migration");
        ServerManager.DeleteServerById(known.ServerId);
        store = new ServerPersister(folder);
        Check(!store.ImportProfileServers(names, new[] {known}) && !ServerManager.ServerList.Any(),
            "deleted server stays deleted on retry");
        Check(store.ImportProfileServers(names, new[] {known, later}) &&
            store.ReadUserServers().Single().ServerId == later.ServerId, "import only previously unresolved name");
        var local = ServerManager.ServerList.Single();
        local.CustomLaunchPath = "local-client.exe";
        store.WriteServerListToFile(new[] {local});
        File.Copy(Path.Combine(folder, "UserServerList.xml"), Path.Combine(folder, "PublishedWildWestServerList.xml"), true);
        Check(store.ReadUserServers().Single().CustomLaunchPath == "local-client.exe" &&
            string.IsNullOrEmpty(store.ReadCachedWildWestServers().Single().CustomLaunchPath),
            "only user server XML may select an executable");
        var catalog = new ServerPersister.ServerData { ServerName = "MixedCase", ServerId = Guid.NewGuid(),
            ConnectionString = "localhost:9002", CustomLaunchPath = "catalog-client.exe" };
        var profile = new Profile();
        profile.StoreCharacterSetting(new CharacterSetting { AccountName = "user", ServerName = "MIXEDCASE",
            Active = true, ChosenCharacter = "Selected" });
        Check(store.ImportProfileServers(profile.GetAllServerNames(), new[] {catalog}), "unique server case fallback");
        var added = store.ReadUserServers().Single(s => s.ServerId == catalog.ServerId);
        Check(added.ServerName == "MIXEDCASE" && profile.RetrieveCharacterSetting("user", added.ServerName).Active &&
            string.IsNullOrEmpty(added.CustomLaunchPath) && store.ReadUserServers().Single(s => s.ServerId == local.ServerId)
                .CustomLaunchPath == "local-client.exe", "case-sensitive profile lookup and local override survive import");
        Check(!store.ImportProfileServers(new[] {"UNKNOWN"}, new[] {
            new ServerPersister.ServerData {ServerName = "Unknown", ServerId = Guid.NewGuid()},
            new ServerPersister.ServerData {ServerName = "unknown", ServerId = Guid.NewGuid()} }),
            "ambiguous server spelling remains retryable");
        var shared = new ServerPersister.ServerData { ServerName = "Shared", ServerId = Guid.NewGuid(),
            ConnectionString = "localhost:9003" };
        var spellings = new[] {"Shared", "SHARED"};
        Check(store.ImportProfileServers(spellings, new[] {shared}) &&
            store.ImportProfileServers(spellings, new[] {shared}) &&
            store.ReadUserServers().Count(s => s.ServerId == shared.ServerId) == 1,
            "two profile spellings share one server and finish migration");
        var map = new GameSessionMap();
        var config = new Configurator();
        var accounts = new AccountManager(new GameMonitor(map, config));
        var vm = new MainWindowViewModel(accounts, map, config);
        vm.ReloadAccounts(null);
        var user = accounts.UserAccounts.First();
        var profiles = new ProfileManager();
        foreach (var spelling in spellings)
        {
            var alternate = new Profile {Name = spelling == "Shared" ? "Normal" : "Capitals"};
            alternate.StoreAccountState(user.Name, true);
            alternate.StoreCharacterSetting(new CharacterSetting {AccountName = user.Name, ServerName = spelling,
                ChosenCharacter = alternate.Name, Active = true});
            profiles.Save(alternate);
            Settings.Default.LastProfileName = alternate.Name;
            vm.LoadMostRecentProfile();
            var selection = user.Servers.Single(s => s.ServerName == "Shared");
            Check(selection.ServerSelected && selection.ChosenCharacter == alternate.Name && vm.SaveCurrentProfile(),
                "both server spellings preserve the active character");
            var saved = profiles.Load(alternate.Name);
            Check(saved.GetAllServerNames().Single(n => string.Equals(n, "Shared", StringComparison.OrdinalIgnoreCase))
                == spelling, "save retains the original server key");
        }
        Console.WriteLine("Profile server migration retry and local executable checks passed");
    }

    // Match the 1.2 writer's culture-dependent, whole-second command time.
    static void LegacySnapshot(string path, DateTime stamp, params string[] messages)
    {
        LegacySnapshotAt(path, DateTime.UtcNow, stamp, messages);
    }

    static void LegacySnapshotAt(string path, DateTime written, DateTime stamp, params string[] messages)
    {
        var text = new StringBuilder();
        text.AppendLine("FileVersion:1.2");
        text.AppendFormat("Timestamp=TimeUtc:'{0:o}'\r\n", written);
        text.AppendFormat("AcknowledgementUtc:{0:o}\r\nCommandCount:{1}\r\n", DateTime.MinValue, messages.Length);
        for (int i = 0; i < messages.Length; ++i)
            text.AppendFormat("Command{0}=TimeStampUtc:'{1}' CommandString:'{2}'\r\n", i + 1, stamp, messages[i]);
        File.WriteAllText(path, text.ToString());
    }

    static void TestChannelReconnect(bool game, int pid, DateTime start)
    {
        var writer = new ChannelWriter();
        var original = new Channel(game, pid, start);
        var stamp = start.AddSeconds(10);
        original.EnqueueOutbound(new Command(stamp, "first"));
        original.EnqueueOutbound(new Command(stamp.AddTicks(1), "pending"));
        writer.WriteCommandsToFile(original);
        var output = writer.GetChannelOutboundFilepath(original);
        var input = writer.GetChannelInboundFilepath(original);
        var wire = new CommandWriter();
        wire.WriteCommandsToFile(new CommandSet(new Command[0], stamp), input);
        var restarted = new Channel(game, pid, start);
        restarted.EnqueueOutbound(new Command(stamp, "new"));
        bool locked = false;
        using (File.Open(output, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            try { writer.WriteCommandsToFile(restarted); }
            catch (IOException) { locked = true; }
        }
        Check(locked && restarted.NeedsToWrite, "busy previous snapshot retries recovery");
        writer.WriteCommandsToFile(restarted);
        var recovered = wire.ReadCommandsFromFile(output).Commands;
        Check(recovered.Select(c => c.CommandString).SequenceEqual(new[] {"pending", "new"}) &&
            recovered[0].TimeStampUtc == stamp.AddTicks(1) && recovered[1].TimeStampUtc > recovered[0].TimeStampUtc,
            "first write preserves unacknowledged commands ahead of fresh commands");
        restarted = new Channel(game, pid, start);
        writer.ReadCommandsFromFile(restarted);
        writer.WriteCommandsToFile(restarted);
        Check(wire.ReadCommandsFromFile(output).Commands.Count == 2, "read-first reconnect retains pending batch once");
        wire.WriteCommandsToFile(new CommandSet(new Command[0], recovered.Last().TimeStampUtc), input);
        writer.WriteCommandsToFile(new Channel(game, pid, start));
        Check(wire.ReadCommandsFromFile(output).Commands.Count == 0, "acknowledged commands stay retired on restart");
        var old = new Channel(game, pid, start);
        old.EnqueueOutbound(new Command(start.AddSeconds(20), "previous process"));
        writer.WriteCommandsToFile(old);
        writer.WriteCommandsToFile(new Channel(game, pid, start.AddSeconds(30)));
        Check(!wire.ReadCommandsFromFile(output).Commands.Any(), "reused PID ignores prior process commands");

        DateTime second = start.AddSeconds(60);
        second = second.AddTicks(-(second.Ticks % TimeSpan.TicksPerSecond));
        var receiver = new Channel(game, pid, start);
        LegacySnapshotAt(input, second.AddMilliseconds(100), second, "A");
        writer.ReadCommandsFromFile(receiver);
        writer.WriteCommandsToFile(receiver);
        Check(receiver.DequeueInbound().CommandString == "A" && wire.ReadCommandsFromFile(output).Acknowledgement < second,
            "late poll cannot acknowledge unpublished same-second commands");
        LegacySnapshotAt(input, second.AddSeconds(1), second, "A", "B");
        receiver = new Channel(game, pid, start);
        writer.ReadCommandsFromFile(receiver);
        writer.WriteCommandsToFile(receiver);
        Check(receiver.DequeueInbound().CommandString == "B" && receiver.DequeueInbound() == null &&
            wire.ReadCommandsFromFile(output).Acknowledgement == second.AddSeconds(1).AddTicks(-1),
            "sender closes the second and only newly published commands are delivered");
    }

    // Exercise the original DLL in the test process using only explicit synthetic
    // paths. Its FileLocations class always points to the real roaming profile.
    static void TestInstalledFilter(string file)
    {
        var assembly = Assembly.LoadFile(file);
        var oldChannel = assembly.GetType("ThwargFilter.Channels.Channel", true);
        var oldCommand = assembly.GetType("ThwargFilter.Channels.Command", true);
        var oldSet = assembly.GetType("ThwargFilter.Channels.CommandSet", true);
        var oldWriter = assembly.GetType("ThwargFilter.Channels.CommandWriter", true);
        var legacy = Activator.CreateInstance(oldWriter, true);
        var peer = oldChannel.GetMethod("MakeGameChannel").Invoke(null, null);
        var start = DateTime.UtcNow.AddMinutes(-2);
        var launcher = new Channel(false, 100025, start);
        var writer = new ChannelWriter();
        string input = writer.GetChannelInboundFilepath(launcher);
        string output = writer.GetChannelOutboundFilepath(launcher);
        Func<object> pending = () => oldChannel.GetMethod("GetOutboundCommands").Invoke(peer, null);
        Action<DateTime, string> queue = (when, text) => oldChannel.GetMethod("EnqueueOutbound")
            .Invoke(peer, new[] {Activator.CreateInstance(oldCommand, when, text)});
        Action<DateTime> publish = ack => oldWriter.GetMethod("WriteCommandsToFile").Invoke(legacy,
            new object[] {Activator.CreateInstance(oldSet, pending(), ack), input});
        Func<object> receive = () => {
            var batch = oldWriter.GetMethod("ReadCommandsFromFile").Invoke(legacy, new object[] {output});
            oldChannel.GetMethod("ProcessAcknowledgement").Invoke(peer, new[] {oldSet.GetField("Acknowledgement").GetValue(batch)});
            return ((System.Collections.IEnumerable)oldSet.GetField("Commands").GetValue(batch)).Cast<object>().Single();
        };

        DateTime second = start.AddSeconds(30);
        second = second.AddTicks(-(second.Ticks % TimeSpan.TicksPerSecond));
        queue(second.AddMilliseconds(1), "A");
        publish(start);
        // Model a heartbeat written early in the second and polled much later.
        var lines = File.ReadAllLines(input);
        lines[1] = string.Format("Timestamp=TimeUtc:'{0:o}'", second.AddMilliseconds(100));
        File.WriteAllLines(input, lines);
        queue(second.AddMilliseconds(950), "B");
        writer.ReadCommandsFromFile(launcher);
        Check(launcher.DequeueInbound().CommandString == "A", "original filter sends first command");
        launcher.EnqueueOutbound(new Command(DateTime.UtcNow, "it's pending"));
        writer.WriteCommandsToFile(launcher);
        launcher = new Channel(false, 100025, start);
        writer.WriteCommandsToFile(launcher);
        var command = receive();
        Check((string)oldCommand.GetField("CommandString").GetValue(command) == "it's pending" &&
            ((System.Collections.ICollection)pending()).Count == 2, "original filter reads pending command and holds unfinished second");
        publish(start);
        queue(second.AddSeconds(1), "C");
        publish(start);
        writer.ReadCommandsFromFile(launcher);
        Check(launcher.DequeueInbound().CommandString == "B" && launcher.DequeueInbound().CommandString == "C" &&
            launcher.DequeueInbound() == null, "original filter delivers delayed commands in order across reconnect");
        writer.WriteCommandsToFile(launcher);
        receive();
        Check(((System.Collections.ICollection)pending()).Count == 0, "original filter processes full acknowledgement");
        publish((DateTime)oldCommand.GetField("TimeStampUtc").GetValue(command));
        writer.ReadCommandsFromFile(launcher);
        Check(!launcher.HasOutboundCommands(), "launcher accepts original filter acknowledgement");
        // Use the installed 1.2 serializer as the former sender, then reconnect
        // with the new writer while the receiver still holds the legacy receipt.
        var game = new Channel(true, 100028, start);
        input = writer.GetChannelInboundFilepath(game);
        queue(second.AddMilliseconds(20), "First");
        queue(second.AddMilliseconds(70), "Second");
        publish(start);
        lines = File.ReadAllLines(input);
        lines[1] = string.Format("Timestamp=TimeUtc:'{0:o}'", second.AddMilliseconds(150));
        File.WriteAllLines(input, lines);
        writer.ReadCommandsFromFile(game);
        writer.WriteCommandsToFile(game);
        Check(game.DequeueInbound().CommandString == "First" && game.DequeueInbound().CommandString == "Second",
            "original wire batch reaches current filter");
        var replacement = new Channel(false, 100028, start);
        writer.WriteCommandsToFile(replacement);
        var recovered = oldWriter.GetMethod("ReadCommandsFromFile").Invoke(legacy, new object[] {input});
        Check(((System.Collections.IEnumerable)oldSet.GetField("Commands").GetValue(recovered)).Cast<object>()
            .Select(c => (string)oldCommand.GetField("CommandString").GetValue(c)).SequenceEqual(new[] {"First", "Second"}),
            "original filter understands recovered wire batch");
        writer.ReadCommandsFromFile(game);
        Check(game.DequeueInbound() == null, "original sender to current sender does not replay the second command");
        writer.WriteCommandsToFile(game);
        writer.ReadCommandsFromFile(replacement);
        Check(!replacement.HasOutboundCommands(), "previously delivered legacy commands are acknowledged");
        Console.WriteLine("Bidirectional command checks passed with ThwargFilter " + assembly.GetName().Version);
    }

    static void TestProtocolTransition(bool game, int pid, DateTime start)
    {
        var writer = new ChannelWriter();
        var receiver = new Channel(game, pid, start);
        var input = writer.GetChannelInboundFilepath(receiver);
        var second = start.AddSeconds(10);
        second = second.AddTicks(-(second.Ticks % TimeSpan.TicksPerSecond));
        LegacySnapshotAt(input, second.AddMilliseconds(300), second, "A", "A");
        writer.ReadCommandsFromFile(receiver);
        writer.WriteCommandsToFile(receiver);
        Check(receiver.DequeueInbound().CommandString == "A" && receiver.DequeueInbound().CommandString == "A",
            "both identical legacy commands are delivered before reconnect");
        // The new sender inherits a snapshot whose first two commands were
        // delivered and whose third command hasn't been polled yet.
        LegacySnapshotAt(input, second.AddMilliseconds(800), second, "A", "A", "B");
        writer.WriteCommandsToFile(new Channel(!game, pid, start));
        var sender = new Channel(!game, pid, start);
        sender.EnqueueOutbound(new Command(DateTime.UtcNow, "C"));
        writer.WriteCommandsToFile(sender);
        receiver = new Channel(game, pid, start);
        writer.ReadCommandsFromFile(receiver);
        Check(receiver.DequeueInbound().CommandString == "B" && receiver.DequeueInbound().CommandString == "C" &&
            receiver.DequeueInbound() == null, "two sender restarts preserve the unseen suffix without replaying A");
        writer.WriteCommandsToFile(receiver);
        writer.ReadCommandsFromFile(sender);
        Check(!sender.HasOutboundCommands(), "legacy and current commands retire together");
    }

    static void TestIdleChannel(bool game, int pid)
    {
        var writer = new ChannelWriter();
        var start = DateTime.UtcNow.AddHours(-3);
        var peer = new Channel(!game, pid, start);
        var receiver = new Channel(game, pid, start);
        var input = writer.GetChannelInboundFilepath(receiver);
        var output = writer.GetChannelOutboundFilepath(receiver);
        var wire = new CommandWriter();
        var stale = DateTime.UtcNow.AddHours(-2);
        wire.WriteCommandsToFile(new CommandSet(new[] {new Command(stale, "expired")}, DateTime.UtcNow), input);
        wire.WriteCommandsToFile(new CommandSet(new Command[0], start), output);
        foreach (string file in new[] {input, output})
        {
            var lines = File.ReadAllLines(file);
            lines[1] = string.Format("Timestamp=TimeUtc:'{0:o}'", stale);
            File.WriteAllLines(file, lines);
        }
        receiver.EnqueueOutbound(new Command(DateTime.UtcNow.AddSeconds(-1), "fresh"));
        writer.WriteCommandsToFile(receiver);
        writer.ReadCommandsFromFile(receiver);
        string extended = "I'm \"ready\"";
        Check(receiver.DequeueInbound() == null && receiver.HasOutboundCommands() &&
            receiver.TryEnqueueOutbound(new Command(DateTime.UtcNow, extended)),
            "idle 1.3 peer supplies version only, never expired commands or acknowledgements");
        writer.WriteCommandsToFile(receiver);
        writer.ReadCommandsFromFile(peer);
        Check(peer.DequeueInbound().CommandString == "fresh" && peer.DequeueInbound().CommandString == extended,
            "idle reconnect delivers extended commands without a warm-up message");
        var reused = new Channel(game, pid, DateTime.UtcNow.AddMinutes(-5));
        writer.ReadCommandsFromFile(reused);
        Check(!reused.TryEnqueueOutbound(new Command(DateTime.UtcNow, extended)),
            "an idle snapshot predating the process cannot negotiate 1.3");
        LegacySnapshotAt(input, stale, stale, "old legacy");
        var legacy = new Channel(game, pid, start);
        writer.ReadCommandsFromFile(legacy);
        Check(legacy.DequeueInbound() == null && !legacy.TryEnqueueOutbound(new Command(DateTime.UtcNow, extended)),
            "an expired 1.2 snapshot never enables extended format");
    }

    static void TestLegacyChannels()
    {
        var writer = new ChannelWriter();
        foreach (bool game in new[] {true, false})
        {
            var start = DateTime.UtcNow.AddMinutes(-2);
            int pid = game ? 100001 : 100002;
            TestChannelReconnect(game, pid + 10, start);
            TestProtocolTransition(game, pid + 100, start);
            TestIdleChannel(game, pid + 200);
            var receiver = new Channel(game, pid, start);
            string input = writer.GetChannelInboundFilepath(receiver);
            string output = writer.GetChannelOutboundFilepath(receiver);
            DateTime stamp = start.AddSeconds(5);
            string first = "broadcast /say I'm ready";
            LegacySnapshot(input, stamp, first);
            writer.ReadCommandsFromFile(receiver);
            Check(receiver.DequeueInbound().CommandString == first, "first 1.2 command");
            writer.WriteCommandsToFile(receiver);
            var ack = File.ReadLines(output).Single(line => line.StartsWith("AcknowledgementUtc:"));
            Check(DateTime.Parse(ack.Substring("AcknowledgementUtc:".Length)).Ticks >= stamp.Ticks,
                "ack covers fractional part for 1.2 sender");
            writer.ReadCommandsFromFile(receiver);
            Check(receiver.DequeueInbound() == null, "no repeated snapshot");
            LegacySnapshot(input, stamp, first, first, "last");
            receiver = new Channel(game, pid, start);
            writer.ReadCommandsFromFile(receiver);
            Check(receiver.DequeueInbound().CommandString == first && receiver.DequeueInbound().CommandString == "last" &&
                receiver.DequeueInbound() == null, "same-second additions across receiver restart");
            receiver = new Channel(game, pid, start);
            writer.ReadCommandsFromFile(receiver);
            Check(receiver.DequeueInbound() == null, "no replay after second restart");
            Check(!receiver.TryEnqueueOutbound(new Command(DateTime.UtcNow, "I'm \"here\"")) &&
                !receiver.TryEnqueueOutbound(new Command(DateTime.UtcNow, "line\nbreak")) && !receiver.HasOutboundCommands(),
                "no empty fallback to legacy peer");
            Check(receiver.TryEnqueueOutbound(new Command(DateTime.UtcNow, first)), "plain command for legacy peer");
            writer.WriteCommandsToFile(receiver);
            Check(File.ReadAllText(output).Contains("CommandString:\"" + first + "\""), "legacy-readable apostrophe");
            var another = new Channel(game, pid, start.AddMinutes(1));
            writer.ReadCommandsFromFile(another);
            Check(another.DequeueInbound() == null, "ignore stale commands after PID reuse");
            LegacySnapshot(input, another.StartUtc, "startup");
            writer.ReadCommandsFromFile(another);
            Check(another.DequeueInbound().CommandString == "startup", "startup second accepted");

            DateTime open = DateTime.UtcNow.AddSeconds(5);
            LegacySnapshot(input, open, "early");
            writer.ReadCommandsFromFile(another);
            writer.WriteCommandsToFile(another);
            ack = File.ReadLines(output).Single(line => line.StartsWith("AcknowledgementUtc:"));
            Check(DateTime.Parse(ack.Substring("AcknowledgementUtc:".Length)).Ticks <
                open.Ticks - open.Ticks % TimeSpan.TicksPerSecond, "do not acknowledge an unfinished second");
            LegacySnapshot(input, open, "early", "late");
            writer.ReadCommandsFromFile(another);
            Check(another.DequeueInbound().CommandString == "early" && another.DequeueInbound().CommandString == "late" &&
                another.DequeueInbound() == null, "later command in an unfinished second");
        }
        var legacy = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Legacy.ThwargFilter.dll");
        if (File.Exists(legacy)) TestInstalledFilter(legacy);
        Console.WriteLine("Legacy command precision, acknowledgements, restart and peer version checks passed");
    }
}
