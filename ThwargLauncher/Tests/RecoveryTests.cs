using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Threading;
using ThwargFilter;
using ThwargLauncher;
using Settings = ThwargLauncher.Properties.Settings;
using Failure = ThwargLauncher.ClientRecovery.Failure;

partial class RegressionTests
{
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern IntPtr CreateWindowEx(uint exStyle, string windowClass, string title, uint style,
        int x, int y, int width, int height, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr data);

    // A non-activating, off-screen dialog in a separate process exercises the
    // same cross-process text read as the retail Windows message box.
    static int RunRecoveryClient(string mode, string signal)
    {
        if (mode != "silent")
        {
            const uint toolNoActivate = 0x08000080, visiblePopup = 0x90000000, visibleChild = 0x50000000;
            var dialog = CreateWindowEx(toolNoActivate, "#32770", "Game Error", visiblePopup,
                -32000, -32000, 300, 150, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
            string text = mode == "timeout"
                ? "Failed to establish connection to the server: (Client timed out the connection) (23000010:07CF6BF2)"
                : "Failed to establish connection to the server: Invalid credentials";
            if (dialog == IntPtr.Zero || CreateWindowEx(0, "Static", text, visibleChild,
                0, 0, 280, 130, dialog, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero) == IntPtr.Zero) return 2;
        }
        var clock = Stopwatch.StartNew();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
        timer.Tick += (sender, args) => {
            if (File.Exists(signal + ".stop") || clock.Elapsed.TotalSeconds > 30)
                Dispatcher.CurrentDispatcher.InvokeShutdown();
        };
        timer.Start();
        File.WriteAllText(signal, mode);
        Dispatcher.Run();
        return 0;
    }

    static Process StartRecoveryClient(string mode, string signal)
    {
        var process = Process.Start(new ProcessStartInfo(Assembly.GetExecutingAssembly().Location,
            "--recovery-client " + mode + " \"" + signal + "\"") { UseShellExecute = false, CreateNoWindow = true });
        Check(SpinWait.SpinUntil(() => File.Exists(signal) || process.HasExited, 5000) && !process.HasExited,
            "start recovery client " + mode);
        return process;
    }

    // When supplied, exercise the original filter's serializer against the
    // same synthetic paths and account as the current filter.
    static void WriteTestHeartbeat(string file, HeartbeatGameStatus status, bool legacy)
    {
        var dll = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Legacy.ThwargFilter.dll");
        if (legacy && File.Exists(dll))
        {
            var assembly = Assembly.LoadFile(dll);
            var old = assembly.GetType("ThwargFilter.HeartbeatGameStatus", true);
            var message = Activator.CreateInstance(old);
            foreach (var field in new[] { "AccountName", "ServerName", "CharacterName", "IsOnline", "LastServerDispatchSecondsAgo" })
                old.GetField(field).SetValue(message, typeof(HeartbeatGameStatus).GetField(field).GetValue(status));
            assembly.GetType("ThwargFilter.LaunchControl", true)
                .GetMethod("RecordHeartbeatStatus", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)
                .Invoke(null, new[] { file, message });
        }
        else
        {
            LaunchControl.RecordHeartbeatStatus(file, status);
            if (legacy)
                File.WriteAllLines(file, File.ReadAllLines(file).Where(x => !x.StartsWith("ProcessStartUtcTicks:")));
        }
    }

    static void WriteRecoveryHeartbeat(GameSession session, int seconds, bool online, bool legacy,
        string character, string requested = null)
    {
        var file = session.ProcessStatusFilepath;
        WriteTestHeartbeat(file, new HeartbeatGameStatus {
            AccountName = session.AccountName, ServerName = session.ServerName, IsOnline = online,
            LastServerDispatchSecondsAgo = online ? 0 : 121, CharacterName = requested ?? character }, legacy);
        var lines = File.ReadAllLines(file).Select(x =>
            x.StartsWith("ProcessStartUtcTicks:") ? "ProcessStartUtcTicks:" + session.StartUtc.Ticks :
            x.StartsWith("ProcessId:") ? "ProcessId:" + session.ProcessId :
            x.StartsWith("UptimeSeconds:") ? "UptimeSeconds:" + seconds :
            x.StartsWith("ActualCharacterName:") ? "ActualCharacterName:" + character : x);
        File.WriteAllLines(file, lines);
        File.SetLastWriteTimeUtc(file, session.StartUtc.AddSeconds(seconds));
    }

    static void TestClientRecovery(MainWindowViewModel vm, GameMonitor monitor, GameSessionMap map)
    {
        var settings = Settings.Default;
        bool auto = settings.AutoRelaunch, never = settings.NeverKillClients, simple = settings.LastUsedSimpleLaunch;
        settings.AutoRelaunch = true;
        settings.NeverKillClients = settings.LastUsedSimpleLaunch = false;
        int retries = 0;
        EventHandler onExit = (sender, args) => ++retries;
        monitor.GameDiedEvent += onExit;
        try
        {
            var simpleSession = map.StartLaunchingSession(new LaunchItem {
                ServerName = "Alias", AccountName = "user", IsSimpleLaunch = true });
            Check(simpleSession.Recovery == null, "simple launches remain unmanaged after switching views");
            map.EndLaunchingSession(simpleSession);
            foreach (string mode in new[] { "timeout", "dialog-with-filter", "silent", "offline", "legacy" })
            {
                var item = MainWindow.BuildLaunchList(vm, monitor, map).GetLaunchList().Single();
                var session = map.StartLaunchingSession(item);
                var signal = Path.Combine(root, "client-" + mode);
                bool dialog = mode == "timeout" || mode == "dialog-with-filter";
                var child = StartRecoveryClient(dialog ? "timeout" : "silent", signal);
                map.BindProcess(session, child);
                int before = retries;
                var start = session.StartUtc;
                Action<int> poll = seconds => monitor.PerformReadProcessFiles(start.AddSeconds(seconds));
                Check(session.Recovery != null, "advanced launch owns its recovery");
                if (mode == "timeout")
                {
                    Check(new GameLauncher().WaitForLogin(child, item, start, Stopwatch.StartNew(),
                        TimeSpan.FromMilliseconds(200)) == null, "no response at login timeout");
                    poll(30); poll(33);
                    Check(!child.HasExited, "do not close a starting client");
                }
                map.EndLaunchingSession(session);
                if (mode == "timeout")
                {
                    var otherSignal = signal + "-other";
                    using (var other = StartRecoveryClient("other", otherSignal))
                    {
                        Check(ThwargUtils.WindowFinder.CheckClientWindows(other.Id) == Failure.None,
                            "ignore a different error and another process's timeout");
                        File.WriteAllText(otherSignal + ".stop", "");
                        Check(other.WaitForExit(3000), "unrelated client exits normally");
                    }
                    settings.AutoRelaunch = false; poll(41); poll(44);
                    settings.AutoRelaunch = true; settings.NeverKillClients = true; poll(47); poll(50);
                    settings.NeverKillClients = false; settings.LastUsedSimpleLaunch = true; poll(53); poll(56);
                    settings.LastUsedSimpleLaunch = false; session.SuppressRelaunch = true; poll(59); poll(62);
                    session.SuppressRelaunch = false; poll(65); poll(65);
                    Check(!child.HasExited && session.Status == ServerAccountStatusEnum.Warning &&
                        MainWindow.BuildLaunchList(vm, monitor, map).GetLaunchItemCount() == 0,
                        "respect settings, cancellation, and keep reservation during the first observation");
                    poll(68);
                }
                else if (mode == "dialog-with-filter")
                {
                    WriteRecoveryHeartbeat(session, 41, true, true, "Hero"); poll(41);
                    WriteRecoveryHeartbeat(session, 44, true, true, "Hero"); poll(44);
                    Check(!child.HasExited && session.Confirmed, "online legacy heartbeat vetoes dialog recovery");
                    WriteRecoveryHeartbeat(session, 170, false, true, "LoginNotComplete"); poll(170);
                    WriteRecoveryHeartbeat(session, 173, false, true, "LoginNotComplete"); poll(173);
                }
                else if (mode == "silent")
                {
                    poll(41); poll(81); poll(161);
                    Check(!child.HasExited && map.StartLaunchingSession(item.ServerName, item.AccountName) == null,
                        "no response alone cannot kill or duplicate an unconfirmed client");
                    WriteRecoveryHeartbeat(session, 162, true, true, "Hero");
                    poll(162);
                    Check(session.Confirmed && session.Status == ServerAccountStatusEnum.Running, "late legacy heartbeat");
                    poll(195); poll(235);
                    Check(!child.HasExited && session.Status == ServerAccountStatusEnum.Warning, "stale heartbeat alone is safe");
                    bool resume = false;
                    session.Recovery = new ClientRecovery(pid => {
                        if (resume) WriteRecoveryHeartbeat(session, 366, true, false, "Hero");
                        return Failure.HungWindow;
                    });
                    poll(238); poll(241); poll(300);
                    Check(!child.HasExited, "temporary hang and a long polling gap cannot terminate a client");
                    WriteRecoveryHeartbeat(session, 303, true, true, "Hero");
                    poll(303);
                    Check(session.Status == ServerAccountStatusEnum.Running, "heartbeat clears pending recovery");
                    for (int i = 336; i < 366; i += 3) poll(i);
                    Check(!child.HasExited, "allow 30 seconds of sustained nonresponse after stalling");
                    resume = true;
                    poll(366); poll(369);
                    Check(!child.HasExited && session.Status == ServerAccountStatusEnum.Running,
                        "a new heartbeat during the window check vetoes termination");
                    resume = false;
                    for (int i = 399; i <= 429; i += 3) poll(i);
                }
                else
                {
                    bool legacy = mode == "legacy";
                    WriteRecoveryHeartbeat(session, 40, true, legacy, "Hero"); poll(40);
                    WriteRecoveryHeartbeat(session, 162, false, legacy, "", "Requested"); poll(162);
                    WriteRecoveryHeartbeat(session, 165, false, legacy, "", "Requested"); poll(165);
                    var pending = LaunchControl.GetHeartbeatStatus(session.ProcessStatusFilepath);
                    Check(pending.IsValid && pending.Status.CharacterName == "Requested" &&
                        string.IsNullOrEmpty(pending.Status.ActualCharacterName) &&
                        (pending.Status.ProcessStartUtcTicks == 0) == legacy &&
                        !session.Recovery.Requested && !child.HasExited && retries == before,
                        "a requested character with no actual login must never authorize termination: " + mode);
                    WriteRecoveryHeartbeat(session, 170, false, legacy, "LoginNotComplete"); poll(170);
                    WriteRecoveryHeartbeat(session, 173, false, legacy, "LoginNotComplete"); poll(173);
                    WriteRecoveryHeartbeat(session, 176, false, legacy, "Hero"); poll(176); poll(179);
                    Check(!child.HasExited, "idle character selection and duplicate offline samples are safe");
                    WriteRecoveryHeartbeat(session, 182, true, legacy, "Hero"); poll(182);
                    settings.NeverKillClients = true;
                    WriteRecoveryHeartbeat(session, 304, false, legacy, "Hero"); poll(304);
                    WriteRecoveryHeartbeat(session, 307, false, legacy, "Hero"); poll(307);
                    Check(!child.HasExited, "Never Kill Clients also protects offline sessions");
                    settings.NeverKillClients = false;
                    WriteRecoveryHeartbeat(session, 310, false, legacy, "Hero"); poll(310);
                    WriteRecoveryHeartbeat(session, 313, false, legacy, "Hero");
                    var path = session.ProcessStatusFilepath;
                    File.WriteAllText(path, File.ReadAllText(path).Replace("AccountName:user", "AccountName:other"));
                    File.SetLastWriteTimeUtc(path, start.AddSeconds(313));
                    poll(313);
                    WriteRecoveryHeartbeat(session, 316, false, legacy, "Hero"); poll(316);
                    Check(!child.HasExited, "a mismatched heartbeat cannot authorize recovery");
                    WriteRecoveryHeartbeat(session, 319, false, legacy, "Hero"); poll(319);
                }
                Check(child.WaitForExit(3000) && map.HasSessions && retries == before,
                    "recovery waits for observed exit: " + mode);
                monitor.CheckExitedClients();
                monitor.CheckExitedClients();
                Check(!map.HasSessions && retries == before + 1 &&
                    MainWindow.BuildLaunchList(vm, monitor, map).GetLaunchList().Single().AccountName == item.AccountName,
                    "one relaunch of the affected account after exit: " + mode);
                File.Delete(session.ProcessStatusFilepath);
            }
        }
        finally
        {
            monitor.GameDiedEvent -= onExit;
            settings.AutoRelaunch = auto;
            settings.NeverKillClients = never;
            settings.LastUsedSimpleLaunch = simple;
        }
        Console.WriteLine("Connection timeout, hung client, healthy client and legacy recovery checks passed");
    }
}
