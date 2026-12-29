using System;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Threading;
using ThwargFilter;
using ThwargFilter.Channels;
using ThwargLauncher;
using ThwargLauncher.AccountManagement;
using ThwargLauncher.GameManagement;

partial class RegressionTests
{
    static string root;
    static int passed;
    static void Check(bool ok, string test)
    {
        if (!ok) throw new Exception(test);
        ++passed;
    }

    [STAThread]
    static int Main(string[] args)
    {
        // Child process reports exactly what Windows delivered, using dummy data only.
        if (args.Length != 0)
        {
            if (args[0] == "--hold-inherited-lock")
            {
                // Do not open the MSI. The test depends solely on the inherited lock.
                for (int i = 0; i < 500 && !File.Exists(args[1]); ++i) Thread.Sleep(20);
                return 0;
            }
            if (args[0] == "--preferences") return RunPreferenceProbe(args);
            if (args[0] == "--recovery-client") return RunRecoveryClient(args[1], args[2]);
            if (args[0] == "--short-lifetime") { Thread.Sleep(500); return 0; }
            foreach (var arg in args) Console.WriteLine(Convert.ToBase64String(Encoding.UTF8.GetBytes(arg)));
            return 0;
        }
        try
        {
            root = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Test data");
            Directory.CreateDirectory(root);
            Environment.SetEnvironmentVariable("APPDATA", root);
            FileLocations.AppFolder = root;
            FileLocations.EnsureAllDataFoldersExist();
            PersistenceHelper.SettingsFactory.Get(Path.Combine(root, "settings.xml"));
            AccountParser.AccountFilePath = Path.Combine(root, "Accounts.txt");
            AccountParser.OldAccountFilePath = Path.Combine(root, "old.txt");
            ThwargLauncher.Properties.Settings.Default.SettingsSaving += (sender, e) => e.Cancel = true;
            var launcher = typeof(MainWindow).Assembly;
            var filter = typeof(LaunchControl).Assembly;
            Check(launcher.GetName().Version == filter.GetName().Version &&
                launcher.GetName().Version.ToString() == FileVersionInfo.GetVersionInfo(launcher.Location).FileVersion &&
                filter.GetName().Version.ToString() == FileVersionInfo.GetVersionInfo(filter.Location).FileVersion,
                "the launcher and filter must be a single matched release");
            TestAccounts();
            new System.Windows.Application();
            TestProfilesAndServers();
            TestChannels();
            TestSessions();
            TestUpdateSafety();
            TestLaunch();
            TestReloadAndChooser();
            TestDiscoveryAndCooldown();
            TestServerMigration();
            TestLegacyChannels();
            TestLogCleanup();
            string release = Environment.GetEnvironmentVariable("THWARG_TEST_RELEASE");
            if (!string.IsNullOrEmpty(release)) TestRelease(release);
            Console.WriteLine("Passed {0} assertions", passed);
            return 0;
        }
        catch (Exception e) { Console.Error.WriteLine(e); return 1; }
    }

    static void TestAccounts()
    {
        var parser = new AccountParser();
        var path = AccountParser.AccountFilePath;
        File.WriteAllText(FileLocations.GetCharacterFilePath("Alias", "user"), "{broken");
        string fixture = "# fixture\r\nVersion=2\r\nName=user,Password= a^cb^ec^ud ,Alias=Demo,Future=keep\r\n";
        File.WriteAllText(path, fixture);
        var account = parser.ReadOrMigrateAccounts(null).Single();
        Check(account.Password == " a,b=c^d " && account.Alias == "Demo", "V2 and malformed cache");
        parser.WriteAccounts(new[] {account, new UserAccount("other", "abc")});
        Check(File.ReadAllText(path + ".bak") == fixture, "last good account file");
        var editor = new AccountEditorViewModel(parser.ReadOrMigrateAccounts(null));
        editor.AllAccounts.RemoveAt(1);
        editor.StoreToDisk();
        Check(parser.ReadOrMigrateAccounts(null).Single().GetPropertyByName("Future") == "keep", "delete and preserve fields");
        var edit = new AccountEditorViewModel(new[] {account});
        var passwordField = new System.Windows.Controls.PasswordBox();
        FunctionalFun.UI.PasswordBoxAssistant.SetBindPassword(passwordField, true);
        passwordField.SetBinding(FunctionalFun.UI.PasswordBoxAssistant.BoundPassword, new System.Windows.Data.Binding("Password")
        {
            Source = edit.AllAccounts.Single(),
            Mode = System.Windows.Data.BindingMode.TwoWay,
            UpdateSourceTrigger = System.Windows.Data.UpdateSourceTrigger.PropertyChanged
        });
        Check(passwordField.Password == account.Password, "editor shows saved value");
        passwordField.Password = " first edit ";
        passwordField.Password = "  second edit  ";
        Check(edit.AllAccounts.Single().Password == "  second edit  " && account.Password == " a,b=c^d ", "staged edit");
        edit.StoreToDisk();
        Check(parser.ReadOrMigrateAccounts(null).Single().Password == "  second edit  ", "masked editor saves spaces");
        string before = File.ReadAllText(path);
        try { parser.WriteAccounts(new[] {account, new UserAccount("invalid")}); }
        catch (InvalidDataException) { }
        Check(File.ReadAllText(path) == before, "failed save preserves original");
        File.Move(path, path + ".original");
        string old = Path.Combine(root, "users.txt");
        File.WriteAllText(old, "user,old pass word\r\n");
        Check(parser.ReadOrMigrateAccounts(old).Single().Password == "old pass word", "legacy migration");

        var box = new System.Windows.Controls.PasswordBox();
        foreach (var password in new[] { "one space", " leading  and trailing ", "  ", "fün ^,= 'word", "trailing space \\\\" })
        {
            box.Password = password;
            Check(box.Password == password && ClientArguments.CanRepresent(box.Password), "WPF space entry");
            foreach (bool protect in new[] { false, true })
            {
                var user = new UserAccount("user", box.Password) { ProtectPassword = protect };
                parser.WriteAccounts(new[] {user});
                if (protect) Check(File.ReadAllText(path).Contains("Password=,WindowsPassword="), "protected field");
                var saved = parser.ReadOrMigrateAccounts(null).Single();
                Check(saved.ProtectPassword == protect && saved.Password == password, "exact save and reload");
                VerifyClient(saved, ServerModel.ServerEmuEnum.ACE, password);
                VerifyClient(saved, ServerModel.ServerEmuEnum.GDLE, "user:" + password);
            }
        }
        Check(!ClientArguments.CanRepresent("literal\"quote"), "reject unrepresentable literal quote");
        Console.WriteLine("Account, WPF password, ACE and GDLE argument checks passed");
    }

    // The retail tokenizer toggles quoting on double quotes and splits on unquoted spaces.
    static string[] RetailArguments(string command)
    {
        bool quoted = false;
        var result = new List<string>();
        var word = new StringBuilder();
        foreach (char c in command + " ")
        {
            if (c == '"') quoted = !quoted;
            else if (c == ' ' && !quoted)
            {
                if (word.Length > 0) result.Add(word.ToString());
                word.Clear();
            }
            else word.Append(c);
        }
        return result.ToArray();
    }

    static void VerifyClient(UserAccount saved, ServerModel.ServerEmuEnum emu, string expected)
    {
        var item = new LaunchItem { AccountName = saved.Name, Password = saved.Password,
            ServerName = "Alias", IpAndPort = "127.0.0.1:9000", EMU = emu };
        var info = GameLauncher.BuildStartInfo(Assembly.GetExecutingAssembly().Location, item);
        var retail = RetailArguments(ClientArguments.Quote(info.FileName) + " " + info.Arguments);
        info.RedirectStandardOutput = true;
        using (var process = Process.Start(info))
        {
            Check(process.WaitForExit(5000) && process.ExitCode == 0, "argument probe exited");
            var args = process.StandardOutput.ReadToEnd().Split(new[] {'\r','\n'}, StringSplitOptions.RemoveEmptyEntries)
                .Select(x => Encoding.UTF8.GetString(Convert.FromBase64String(x))).ToArray();
            Check(retail[0] == info.FileName && args.SequenceEqual(retail.Skip(1)), "retail and Windows agree");
            var option = emu == ServerModel.ServerEmuEnum.ACE ? "-v" : "-a";
            int index = Array.IndexOf(args, option);
            Check(index >= 0 && args[index + 1] == expected, "exact password at client");
        }
    }

    static void TestProfilesAndServers()
    {
        var server = new ServerModel { ServerName = "Alias", ServerId = Guid.NewGuid(), ServerIpAndPort = "localhost:9000",
            VisibilitySetting = ServerModel.VisibilityEnum.Invisible, CustomLaunchPath = "alternate.exe" };
        ServerManager.ServerList.Add(server);
        var store = new ServerPersister(Path.Combine(root, "Servers"));
        foreach (var status in new[] { ServerModel.StatusEnum.Inactive, ServerModel.StatusEnum.Shutdown })
        {
            server.ServerStatus = status;
            store.WriteServerListToFile(new[] {server});
            Check(store.ReadUserServers().Single().ServerStatus == status, "server status " + status);
        }
        var map = new GameSessionMap();
        var config = new Configurator();
        var manager = new AccountManager(new GameMonitor(map, config));
        var vm = new MainWindowViewModel(manager, map, config);
        manager.ReloadAccounts(null);
        var account = manager.UserAccounts.Single();
        var row = account.Servers.Single();
        var profile = new Profile { Name = "Example" };
        profile.StoreAccountState("user", true);
        profile.StoreCharacterSetting(new CharacterSetting { AccountName = "user", ServerName = "Alias",
            ChosenCharacter = "Test Character", Active = true });
        var profiles = new ProfileManager();
        profiles.Save(profile);
        var saved = profiles.Load("Example");
        Check(saved.RetrieveCharacterSetting("user", "Alias").ChosenCharacter == "Test Character", "profile round trip");
        var current = typeof(MainWindowViewModel).GetProperty("CurrentProfile", BindingFlags.NonPublic | BindingFlags.Instance);
        current.SetValue(vm, saved, null);
        vm.ApplyCurrentProfileToModel();
        Check(row.ServerSelected && !account.SelectedServers.Any(), "hidden server stays out of queue");
        current.SetValue(vm, new Profile(), null);
        vm.ApplyCurrentProfileToModel();
        Check(!row.ServerSelected && row.ChosenCharacter == "None" && !account.AccountLaunchable, "profile reset");
        Check(LaunchItem.ResolvePath(server.CustomLaunchPath, "second", "third") == "alternate.exe", "server path override");
        var simple = SimpleLaunchWindowViewModel.CreateViewModel(manager);
        var preferences = ThwargLauncher.Properties.Settings.Default;
        preferences.SimpleLaunch_Username = "user";
        preferences.SimpleLaunch_Password = " simple  view ";
        simple.LoadFromSettings();
        Check(simple.Password == " simple  view " && simple.RememberPassword, "legacy Simple View password");
        simple.StoreLogin(preferences);
        simple.Password = "";
        simple.LoadFromSettings();
        Check(simple.Password == " simple  view " && preferences.SimpleLaunch_Password == "", "protected Simple View password");
        simple.RememberPassword = false;
        simple.StoreLogin(preferences);
        Check(preferences.SimpleLaunch_WindowsPassword == "", "forget password");
        simple.SelectedAccount = simple.AccountList.Single();
        simple.ChooseAccount.Execute(null);
        manager.UserAccounts.Clear();
        manager.UserAccounts.Add(new UserAccount("user", "updated"));
        simple.RefreshAccounts();
        Check(simple.Password == "updated", "refresh Simple View login");
        manager.UserAccounts.Clear();
        simple.RefreshAccounts();
        Check(simple.AccountName == "" && simple.Password == "", "clear deleted Simple View login");
        var polling = new ServerMonitor();
        ThwargLauncher.Properties.Settings.Default.CheckServerStatus = true;
        server.ServerIpAndPort = "localhost:70000";
        int snapshots = 0;
        polling.StartMonitor(() => { ++snapshots; return new[] {server}; });
        Check(server.UpStatus == ServerModel.ServerUpStatusEnum.Down, "invalid saved port");
        Check(polling.StopMonitor().Wait(2000) && snapshots == 1, "cancel polling during delay");
        var bytes = new byte[24];
        Check(!ServerMonitor.IsServerReply(new byte[1]) && !ServerMonitor.IsServerReply(bytes), "reject invalid packets");
        bytes[6] = 128;
        bytes[16] = 5;
        Check(!ServerMonitor.IsServerReply(bytes), "reject truncated packet");
        bytes[16] = 4;
        Check(ServerMonitor.IsServerReply(bytes), "legacy server status response");
        bytes[6] = 4;
        Check(!ServerMonitor.IsServerReply(bytes), "short connect header");
        bytes = new byte[52];
        bytes[6] = 4;
        bytes[16] = 32;
        Check(ServerMonitor.IsServerReply(bytes), "connect response");
        // ACE can send a game message alongside the connect header. UDP can
        // deliver the message first, and a short datagram is not conclusive.
        var message = new byte[44];
        message[4] = 6;
        message[16] = 24;
        Check(!ServerMonitor.IsServerReply(message), "unrelated game message alone");
        CheckOnlineReply("ACE connect after unrelated datagrams", message, new byte[1], bytes);

        // Reefcull, Harvestbud and Seedsow answer the tracker with NetError.
        var gdle = new byte[28];
        gdle[6] = 0x10;
        gdle[16] = 8;
        gdle[18] = 1;
        CheckOnlineReply("GDLE NetError indicates a live server", gdle);
        gdle[6] = 0x14;
        Check(!ServerMonitor.IsServerReply(gdle), "short combined connect and NetError headers");
        gdle[6] = 0x20;
        Check(ServerMonitor.IsServerReply(gdle), "NetErrorDisconnect response");
        gdle[16] = 4;
        Check(!ServerMonitor.IsServerReply(gdle), "reject inconsistent NetErrorDisconnect length");
        Array.Resize(ref gdle, 24);
        Check(!ServerMonitor.IsServerReply(gdle), "reject short NetErrorDisconnect");
        gdle[6] = 0x10;
        Check(!ServerMonitor.IsServerReply(gdle), "reject short GDLE NetError");
        Console.WriteLine("Profile, Simple View and server checks passed");
    }

    static void CheckOnlineReply(string scenario, params byte[][] replies)
    {
        using (var endpoint = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0)))
        using (var updated = new ManualResetEvent(false))
        {
            var server = new ServerModel { ServerIpAndPort = endpoint.Client.LocalEndPoint.ToString() };
            server.PropertyChanged += (sender, e) => { if (e.PropertyName == "ConnectionStatus") updated.Set(); };
            var monitor = new ServerMonitor();
            endpoint.Client.ReceiveTimeout = 4000;
            monitor.StartMonitor(() => new[] { server });
            try
            {
                IPEndPoint senderAddress = null;
                Check(endpoint.Receive(ref senderAddress).SequenceEqual(Packet.MakeLoginPacket()), "standard tracker request");
                foreach (var reply in replies) endpoint.Send(reply, reply.Length, senderAddress);
                Check(updated.WaitOne(4500) && server.UpStatus == ServerModel.ServerUpStatusEnum.Up &&
                    server.ConnectionStatus == "✓", scenario);
            }
            finally { monitor.StopMonitor().GetAwaiter().GetResult(); }
        }
    }

    static void TestChannels()
    {
        var game = Channel.MakeGameChannel();
        var launcher = Channel.MakeLauncherChannel(game.ProcessId);
        var writer = new ChannelWriter();
        writer.WriteCommandsToFile(game);
        writer.ReadCommandsFromFile(launcher);
        var stamp = DateTime.UtcNow;
        string[] texts = { "broadcast /say I'm here", "quoted \"word\"", "I'm \"here\": café, =", "newline\nvalue" };
        foreach (var str in texts) launcher.EnqueueOutbound(new Command(stamp, str));
        var path = writer.GetChannelOutboundFilepath(launcher);
        using (File.Open(path, FileMode.Create, FileAccess.ReadWrite, FileShare.None))
        {
            try { writer.WriteCommandsToFile(launcher); }
            catch (IOException) { }
            Check(launcher.NeedsToWrite, "failed send retained");
        }
        writer.WriteCommandsToFile(launcher);
        writer.ReadCommandsFromFile(game);
        writer.ReadCommandsFromFile(game);
        foreach (var str in texts) Check(game.DequeueInbound().CommandString == str, "quoted command and ordering");
        Check(game.DequeueInbound() == null, "no duplicate commands");
        writer.WriteCommandsToFile(game);
        writer.ReadCommandsFromFile(launcher);
        Check(!launcher.HasOutboundCommands(), "acknowledgement");
        var restarted = Channel.MakeGameChannel();
        writer.ReadCommandsFromFile(restarted);
        Check(restarted.DequeueInbound() == null, "no replay on restart for precise timestamps");
        var legacy = DateTime.UtcNow.AddSeconds(2);
        File.WriteAllText(path, string.Format("FileVersion:1.2\r\nTimestamp=TimeUtc:'{0:o}'\r\n" +
            "AcknowledgementUtc:0001-01-01T00:00:00\r\nCommandCount:1\r\n" +
            "Command1=TimeStampUtc:'{0:yyyy-MM-ddTHH:mm:ss}' CommandString:'broadcast /say I'm here'\r\n", legacy));
        writer.ReadCommandsFromFile(game);
        Check(game.DequeueInbound().CommandString == texts[0], "legacy apostrophe");
        var map = new GameSessionMap();
        var commands = new CommandManager(new GameMonitor(map, new Configurator()), map);
        var session = map.StartLaunchingSession("Alias", "user");
        session.CharacterName = "Character";
        LoginCommandsStorage.SetGlobalLoginCommands("first", 1700);
        LoginCommandsStorage.SetLoginCommands("user", "Alias", "Character", "second", 800);
        commands.HandleGameCommandEvent(session, "broadcast /t:");
        commands.HandleGameCommandEvent(session, "createteam name \"missing");
        commands.HandleGameCommandEvent(session, "addlogincmdglobal global");
        commands.HandleGameCommandEvent(session, "addlogincmd local");
        var global = LoginCommandsStorage.GetGlobalLoginCommands();
        var local = LoginCommandsStorage.GetLoginCommands("user", "Alias", "Character");
        Check(global.Commands.SequenceEqual(new[] {"first", "global"}) && global.GetInternalWaitValue() == 1700, "global queue");
        Check(local.Commands.SequenceEqual(new[] {"second", "local"}) && local.GetInternalWaitValue() == 800, "character queue");
        var consumed = new LoginCommandPersister("user", "Alias", "Character").ReadAndCombineQueues();
        consumed.Commands.Clear();
        Check(AfterLoginCompleteMessageQueueManager.TryLog("/tf log local") &&
            AfterLoginCompleteMessageQueueManager.TryLog("/tfglobal log global") &&
            !AfterLoginCompleteMessageQueueManager.TryLog("/tf bc another"), "log prefix routing");
        Check(LoginCommandsStorage.GetGlobalLoginCommands().Commands.Count == 2 &&
            LoginCommandsStorage.GetLoginCommands("user", "Alias", "Character").Commands.Count == 2, "logging preserves commands");
        var concurrent = Channel.MakeLauncherChannel(123);
        System.Threading.Tasks.Parallel.For(0, 100, i => concurrent.EnqueueOutbound(new Command(stamp, i.ToString())));
        Check(concurrent.GetOutboundCommands().Select(c => c.TimeStampUtc).Distinct().Count() == 100, "concurrent commands");
        Console.WriteLine("Command delivery, legacy IPC and login queue checks passed");
    }

    static void TestSessions()
    {
        var map = new GameSessionMap();
        var session = map.StartLaunchingSession("Alias", "user");
        Check(map.StartLaunchingSession("Alias", "user") == null, "exact duplicate launch blocked");
        var otherServer = map.StartLaunchingSession("alias", "user");
        var otherAccount = map.StartLaunchingSession("Alias", "User");
        Check(otherServer != null && otherAccount != null && map.GetAllGameSessions().Count == 3,
            "case-sensitive server and account reservations");
        Check(map.GetGameSessionByServerAccount("alias", "user") == otherServer &&
            map.GetGameSessionByServerAccount("Alias", "User") == otherAccount, "case-sensitive lookup");
        map.EndLaunchingSession(otherServer);
        map.EndLaunchingSession(otherAccount);
        session.CharacterName = "One";
        Check(map.GetGameSessionsByCharacterName("one").Single() == session, "new character");
        session.CharacterName = "Two";
        Check(!map.GetGameSessionsByCharacterName("One").Any(), "old character removed");
        map.EndLaunchingSession(session);
        Check(!map.GetAllGameSessions().Any(), "release failed reservation");
        session = map.StartLaunchingSession("Alias", "user");
        map.BindProcess(session, Process.GetCurrentProcess());
        map.EndLaunchingSession(session);
        map.StartSessionWatcher(session);
        Check(session.GameChannel.ProcessId == session.ProcessId, "channel bound to process");
        Check(map.StartLaunchingSession("Alias", "user") == null, "running unconfirmed client reserved");
        map.Remove(session);
        var replacement = map.StartLaunchingSession("Alias", "user");
        Check(replacement.GameChannel == null && replacement.CharacterName == null, "replacement has no stale channel");
        map.EndLaunchingSession(replacement);
        var status = new HeartbeatGameStatus { ProcessId = 42, UptimeSeconds = 10 };
        var now = DateTime.UtcNow;
        Check(GameMonitor.MatchesInstance(status, 42, now.AddSeconds(-10), now), "legacy heartbeat");
        Check(!GameMonitor.MatchesInstance(status, 43, now.AddSeconds(-10), now), "reject wrong PID");
        status.ProcessStartUtcTicks = now.AddMinutes(-1).Ticks;
        Check(!GameMonitor.MatchesInstance(status, 42, now.AddSeconds(-10), now), "reject reused PID");
        var worker = new LaunchWorker(new BackgroundWorker(), map);
        var done = new ManualResetEvent(false);
        worker.WorkerCompletedEvent += (sender, e) => done.Set();
        worker.LaunchQueue(new ConcurrentQueue<LaunchItem>(), "");
        Check(done.WaitOne(3000) && !worker.IsLaunchDue(), "relaunch cooldown");
        worker.RequestImmediateLaunch();
        Check(worker.IsLaunchDue(), "immediate relaunch");
        var background = new BackgroundWorker();
        worker = new LaunchWorker(background, map);
        var entered = new ManualResetEvent(false);
        var gate = new ManualResetEvent(false);
        done.Reset();
        worker.ReportAccountStatusEvent += (state, item) =>
        {
            if (state == ServerAccountStatusEnum.Starting) { entered.Set(); gate.WaitOne(5000); }
        };
        worker.WorkerCompletedEvent += (sender, e) => done.Set();
        var delayed = new LaunchItem { ServerName = "Delayed", AccountName = "user" };
        var collision = new LaunchItem { ServerName = "delayed", AccountName = "user" };
        var waiting = new ManualResetEvent(false);
        worker.ReportLaunchItemStatusEvent += (notice, item, index, total) =>
        {
            if (notice.IsWaiting && item == collision) waiting.Set();
        };
        worker.LaunchQueue(new ConcurrentQueue<LaunchItem>(new[] {delayed, collision}), "");
        Check(entered.WaitOne(3000), "launch started");
        Check(waiting.WaitOne(2000) && map.GetAllGameSessions().Count == 1, "serialize shared legacy launch file");
        Check(!done.WaitOne(500) && background.IsBusy &&
            map.GetGameSessionStateByServerAccount("Delayed", "user") == ServerAccountStatusEnum.Starting,
            "worker stays busy with delayed launch");
        background.CancelAsync();
        gate.Set();
        Check(done.WaitOne(3000) && !map.GetAllGameSessions().Any(), "cancel waits for children and releases reservation");
        Console.WriteLine("Session and relaunch checks passed");
    }

    // Each child runs the real preference code. Its parent controls exactly
    // when the simulated client is done reading the INI or exits mid-launch.
    static int RunPreferenceProbe(string[] args)
    {
        string target = Path.Combine(args[1], "UserPreferences.ini");
        string custom = args[2] == "custom" ? Path.Combine(args[1], "other.ini") : null;
        string id = args[3];
        using (var entered = EventWaitHandle.OpenExisting(id + ".entered"))
        using (var waiting = EventWaitHandle.OpenExisting(id + ".waiting"))
        using (var finish = EventWaitHandle.OpenExisting(id + ".finish"))
        {
            var elapsed = Stopwatch.StartNew();
            int checks = 0;
            return LaunchManager.WithPreferences(target, custom, () => {
                entered.Set();
                if (!finish.WaitOne(20000)) return 1;
                if (args[4] == "crash") Environment.Exit(42); // Skip all finally blocks.
                return 0;
            }, () => {
                if (++checks == 3) waiting.Set();
                return elapsed.ElapsedMilliseconds > 15000;
            });
        }
    }

    sealed class PreferenceProbe : IDisposable
    {
        readonly Process child;
        readonly EventWaitHandle entered, waiting, finish;
        readonly int expectedExit;

        public PreferenceProbe(string dir, bool custom, bool crash = false)
        {
            string id = "ThwargPreferenceTest." + Guid.NewGuid().ToString("N");
            entered = new EventWaitHandle(false, EventResetMode.ManualReset, id + ".entered");
            waiting = new EventWaitHandle(false, EventResetMode.ManualReset, id + ".waiting");
            finish = new EventWaitHandle(false, EventResetMode.ManualReset, id + ".finish");
            expectedExit = crash ? 42 : 0;
            child = Process.Start(new ProcessStartInfo(Assembly.GetExecutingAssembly().Location,
                "--preferences " + ClientArguments.Quote(dir) + (custom ? " custom " : " ordinary ") +
                id + (crash ? " crash" : " normal")) { UseShellExecute = false, CreateNoWindow = true });
        }

        public bool Entered(int milliseconds = 5000) { return entered.WaitOne(milliseconds); }
        public bool Waiting() { return waiting.WaitOne(5000) && !Entered(0) && !child.HasExited; }
        public bool Finish()
        {
            finish.Set();
            return child.WaitForExit(5000) && child.ExitCode == expectedExit;
        }
        public void Dispose()
        {
            if (!child.HasExited) Finish();
            child.Dispose();
            entered.Dispose();
            waiting.Dispose();
            finish.Dispose();
        }
    }

    static void TestPreferenceIsolation(string target, string custom)
    {
        string baseline = Path.Combine(root, "UserPreferences_base.ini");
        File.WriteAllText(baseline, "7.4 default");
        File.WriteAllText(target, "leftover override");
        Check(LaunchManager.WithPreferences(target, null, () => File.ReadAllText(target)) == "7.4 default" &&
            File.ReadAllText(target + ".pre-upgrade") == "leftover override" &&
            File.ReadAllText(baseline) == "7.4 default", "7.4 default restored with both originals retained");
        File.WriteAllText(target, "edited");
        using (var first = new PreferenceProbe(root, false))
        using (var second = new PreferenceProbe(root.ToUpperInvariant(), false, crash: true))
        {
            Check(first.Entered() && second.Entered() && File.ReadAllText(target) == "edited",
                "ordinary launches overlap in two processes");
            CheckCancelledPreferenceWait(target, custom);
            using (var writer = new PreferenceProbe(root, true))
            {
                Check(writer.Waiting() && File.ReadAllText(target) == "edited", "custom launch waits for ordinary launches");
                Check(first.Finish() && !writer.Entered(250), "last reader still holds its share across path casing");
                Check(second.Finish() && writer.Entered() && File.ReadAllText(target) == "second",
                    "crashed reader releases its share");
                Check(writer.Finish() && File.ReadAllText(target) == "edited", "writer restores the edited defaults");
            }
        }
        foreach (bool customChild in new[] {true, false})
        {
            using (var child = LaunchManager.WithPreferences(target, custom, () => {
                var probe = new PreferenceProbe(root, customChild);
                Check(probe.Waiting() && File.ReadAllText(target) == "custom", "second process waits for custom launch");
                return probe;
            }))
            {
                Check(child.Entered() && File.ReadAllText(target) == (customChild ? "second" : "edited"),
                    "second process sees its own preferences");
                Check(child.Finish() && File.ReadAllText(target) == "edited" &&
                    !File.Exists(target + ".thwarg-original"), "second process restores original preferences");
            }
        }
    }

    static void CheckCancelledPreferenceWait(string target, string custom)
    {
        int checks = 0;
        bool launched = false, cancelled = false;
        try { LaunchManager.WithPreferences(target, custom, () => launched = true, () => ++checks > 3); }
        catch (OperationCanceledException) { cancelled = true; }
        Check(cancelled && !launched, "cancel a blocked preference wait without launching");
    }

    static void TestAbandonedPreferences()
    {
        foreach (bool hasDefault in new[] {true, false})
        {
            string dir = Path.Combine(root, hasDefault ? "abandoned original" : "abandoned absent");
            Directory.CreateDirectory(dir);
            string target = Path.Combine(dir, "UserPreferences.ini");
            if (hasDefault) File.WriteAllText(target, "personal defaults");
            File.WriteAllText(Path.Combine(dir, "other.ini"), "override");
            using (var writer = new PreferenceProbe(dir, true, crash: true))
            {
                Check(writer.Entered() && File.ReadAllText(target) == "override", "custom launch installed the override");
                CheckCancelledPreferenceWait(target, null);
                Check(LaunchManager.WithPreferences(Path.Combine(root, "independent.ini"), null, () => true),
                    "a different preference path is independent");
                File.WriteAllText(target, "interrupted edits");
                using (var reader = new PreferenceProbe(dir, false))
                {
                    Check(reader.Waiting() && File.ReadAllText(target) == "interrupted edits",
                        "a waiting process leaves the active override alone");
                    Check(writer.Finish() && reader.Entered(), "a waiting process acquires the abandoned mutex");
                    Check(hasDefault ? File.ReadAllText(target) == "personal defaults" : !File.Exists(target),
                        "recover the exact prior state before an ordinary launch");
                    Check(File.ReadAllText(Directory.GetFiles(dir, "*.interrupted-*").Single()) == "interrupted edits" &&
                        !File.Exists(target + ".thwarg-original") && !File.Exists(target + ".thwarg-absent"),
                        "preserve interrupted edits and clear the recovery markers");
                    Check(LaunchManager.WithPreferences(target, null, () => true) && reader.Finish(),
                        "ordinary launches overlap after recovery");
                }
            }
        }
    }

    static void TestPreferenceLockLocation(string custom)
    {
        string folder = Path.Combine(root, "Documents", "Asheron's Call");
        string target = Path.Combine(folder, "UserPreferences.ini");
        string legacy = target + ".launch.lock";
        string appLock = Path.Combine(FileLocations.AppFolder, "UserPreferences.lock");
        Directory.CreateDirectory(folder);
        File.WriteAllText(target, "personal defaults");
        Check(LaunchManager.WithPreferences(target, null, () => !File.Exists(legacy) && !File.Exists(appLock)),
            "ordinary launch creates no lock files");
        Check(LaunchManager.WithPreferences(target, custom, () => !File.Exists(legacy) && !File.Exists(appLock)) &&
            File.ReadAllText(target) == "personal defaults", "custom launch creates no lock files");
        File.WriteAllText(legacy, "stale");
        using (File.Open(legacy, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            int checks = 0;
            Check(LaunchManager.WithPreferences(target, null, () => File.ReadAllText(target), () => ++checks > 3)
                == "personal defaults", "inaccessible old lock file cannot prevent an ordinary launch");
        }
        Check(File.ReadAllText(legacy) == "stale", "leave pre-existing files alone");
        string firstRun = Path.Combine(root, "first launch", "UserPreferences.ini");
        Check(LaunchManager.WithPreferences(firstRun, null, () => true) &&
            !Directory.Exists(Path.GetDirectoryName(firstRun)), "ordinary first launch needs no Documents writes");
        Check(LaunchManager.WithPreferences(firstRun, custom, () => File.ReadAllText(firstRun)) == "custom" &&
            !File.Exists(firstRun) && !File.Exists(firstRun + ".launch.lock"), "first custom launch restores absent preferences");
    }

    static void TestLockedPreferenceRestore(string custom)
    {
        foreach (bool hasDefault in new[] {true, false})
        {
            string folder = Path.Combine(root, hasDefault ? "locked default" : "locked absent");
            Directory.CreateDirectory(folder);
            string target = Path.Combine(folder, "UserPreferences.ini");
            if (hasDefault) File.WriteAllText(target, "personal defaults");
            FileStream held = null;
            bool blocked = false;
            try
            {
                try
                {
                    LaunchManager.WithPreferences(target, custom, () => {
                        held = File.Open(target, FileMode.Open, FileAccess.Read, FileShare.Read);
                        return true;
                    });
                }
                catch (IOException) { blocked = true; }
                Check(blocked && held != null, "locked restore is reported to the caller");
                bool launched = false;
                try { LaunchManager.WithPreferences(target, null, () => launched = true); }
                catch (IOException) { }
                Check(!launched, "ordinary launch waits for a successful recovery");
            }
            finally { if (held != null) held.Dispose(); }
            File.WriteAllText(target, "interrupted client edits");
            Check(LaunchManager.WithPreferences(target, null, () => hasDefault
                ? File.ReadAllText(target) == "personal defaults" : !File.Exists(target)),
                "ordinary launch restores the actual prior state after a persistent lock");
            Check(File.ReadAllText(Directory.GetFiles(folder, "*.interrupted-*").Single()) == "interrupted client edits",
                "recovery keeps edits made by the previous client");
            File.WriteAllText(target, "later defaults");
            Check(LaunchManager.WithPreferences(target, null, () => File.ReadAllText(target)) == "later defaults",
                "successful recovery clears its pending state");
        }
    }

    static void TestLaunch()
    {
        var target = Path.Combine(root, "UserPreferences.ini");
        var custom = Path.Combine(root, "custom.ini");
        File.WriteAllText(target, "original");
        File.WriteAllText(custom, "custom");
        TestPreferenceLockLocation(custom);
        try
        {
            LaunchManager.WithPreferences<bool>(target, custom, () => {
                Check(File.ReadAllText(target) == "custom", "custom INI applied");
                throw new IOException();
            });
        }
        catch (IOException) { }
        Check(File.ReadAllText(target) == "original", "INI restored on failure");
        var other = Path.Combine(root, "other.ini");
        File.WriteAllText(other, "second");
        LaunchManager.WithPreferences(target, other, () =>
        {
            Check(File.ReadAllText(target) == "second", "second custom preferences");
            return true;
        });
        Check(File.ReadAllText(target) == "original", "INI restored between launches");
        File.Delete(target);
        LaunchManager.WithPreferences(target, custom, () => true);
        Check(!File.Exists(target), "restore absent INI");
        TestPreferenceIsolation(target, custom);
        TestAbandonedPreferences();
        TestLockedPreferenceRestore(custom);
        using (var self = Process.GetCurrentProcess())
        {
            var now = DateTime.UtcNow.AddSeconds(-1);
            var item = new LaunchItem { ServerName = "Friendly", AccountName = "user" };
            GameRepo.Game.SetAccount("user");
            GameRepo.Game.SetServer("Realm");
            LaunchControl.RecordLaunchInfo("Realm", "user", "Legacy", now);
            Check(LaunchControl.GetLaunchInfo().CharacterName == "Legacy", "legacy launch request");
            LaunchControl.RecordProcessLaunchInfo(self.Id, self.StartTime.ToUniversalTime().Ticks,
                "Friendly", "user", "Alice", now);
            Check(LaunchControl.GetLaunchInfo().CharacterName == "Alice", "process request precedes server name");
            var launcher = new GameLauncher();
            var clock = Stopwatch.StartNew();
            Check(launcher.WaitForLogin(self, item, now, clock, TimeSpan.FromMilliseconds(250)) == null &&
                clock.Elapsed < TimeSpan.FromSeconds(2), "bounded unconfirmed launch");
            LaunchControl.RecordLaunchResponse(DateTime.UtcNow);
            File.WriteAllText(FileLocations.GetCharacterFilePath("Friendly", "user"), "{}");
            var responseFile = FileLocations.GetCurrentLaunchResponseFilePath(item.ServerName, item.AccountName);
            var correct = File.ReadAllText(responseFile);
            File.WriteAllText(responseFile, correct.Replace("ProcessId:" + self.Id, "ProcessId:0"));
            Check(launcher.WaitForLogin(self, item, now, Stopwatch.StartNew(), TimeSpan.FromMilliseconds(100)) == null,
                "reject mismatched launch response");
            File.WriteAllText(responseFile, correct);
            var response = launcher.WaitForLogin(self, item, now, Stopwatch.StartNew(), TimeSpan.FromSeconds(1));
            Check(response != null && response.ProcessId == self.Id && response.ServerNameReported == "Realm", "alias response");
            launcher.StopLaunchEvent += (sender, e) => true;
            Check(launcher.WaitForLogin(self, item, now, Stopwatch.StartNew(), TimeSpan.FromSeconds(10)) == null, "cancel");
        }
        Console.WriteLine("Preferences, alias handshake, timeout and cancellation checks passed");
    }
}
