using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Threading.Tasks;
using ThwargLauncher;
using Settings = ThwargLauncher.Properties.Settings;

partial class RegressionTests
{
    static void TestUpdateSafety()
    {
        var map = new GameSessionMap();
        var session = map.StartLaunchingSession("Server", "User");
        Check(map.HasSessions, "update waits for a pending launch");
        var client = Process.GetCurrentProcess();
        map.BindProcess(session, client);
        client.Dispose();
        Check(map.HasSessions, "readiness never reads HasExited on a disposed session");
        map.Remove(session);
        Check(!map.HasSessions, "installation allowed once monitor removes the last session");

        var settings = Settings.Default;
        settings.NeedsUpgrade = false;
        settings.SimpleLaunch_Password = " old password ";
        settings.SimpleLaunch_WindowsPassword = "";
        AppCoordinator.UpgradeSettings(settings);
        string protectedValue = settings.SimpleLaunch_WindowsPassword;
        Check(settings.SimpleLaunch_Password == "" && SavedPassword.Unprotect(protectedValue) == " old password ",
            "protect the exact password even after an earlier migration");
        settings.SimpleLaunch_Password = "older";
        AppCoordinator.UpgradeSettings(settings);
        Check(settings.SimpleLaunch_WindowsPassword == protectedValue && settings.SimpleLaunch_Password == "",
            "existing protected login wins over a stale plaintext field");

        var release = new UpdateRelease { Version = "7.5.0.0" };
        string cache = Path.Combine(root, "Thwargle Games", "ThwargLauncher", "Updates");
        string owned = Path.Combine(cache, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(owned);
        string part = Path.Combine(owned, release.Filename + ".part");
        string keep = Path.Combine(owned, "unrelated.txt");
        File.WriteAllText(keep, "keep");
        File.WriteAllText(part, "partial");
        string unrelated = Path.Combine(cache, "other");
        Directory.CreateDirectory(unrelated);
        string outside = Path.Combine(unrelated, release.Filename);
        File.WriteAllText(outside, "other package");
        UpdateService.CleanCache(root);
        Check(!File.Exists(part) && File.Exists(keep) && File.Exists(outside), "cleanup is limited to updater files");
        string cancelled = Path.Combine(cache, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(cancelled);
        string file = Path.Combine(cancelled, release.Filename);
        File.WriteAllText(file, "cancelled");
        UpdateService.DiscardDownload(file);
        Check(!Directory.Exists(cancelled), "late cancellation removes the MSI and its own folder");
        Console.WriteLine("Update readiness, saved login migration and cache cleanup passed");
    }

    static void TestHandoff(string saved, UpdateRelease release)
    {
        bool started = false;
        bool failed = false;
        try
        {
            UpdateService.InstallAsync(saved, release, () => { throw new IOException("Save failed"); },
                file => started = true).GetAwaiter().GetResult();
        }
        catch (IOException) { failed = true; }
        Check(failed && !started, "settings failure prevents installer launch");
        var cancelled = new TaskCompletionSource<bool>();
        cancelled.SetCanceled();
        try
        {
            UpdateService.InstallAsync(saved, release, () => cancelled.Task, file => started = true).GetAwaiter().GetResult();
        }
        catch (OperationCanceledException) { }
        Check(!started, "cancelled shutdown cannot leave setup armed");

        byte[] bytes = File.ReadAllBytes(saved);
        File.WriteAllText(saved, "changed after download");
        bool closed = false;
        failed = false;
        try
        {
            UpdateService.InstallAsync(saved, release, () => Task.FromResult(closed = true),
                file => started = true).GetAwaiter().GetResult();
        }
        catch (InvalidDataException) { failed = true; }
        Check(failed && !closed && !started, "recheck package before shutting down");
        File.WriteAllBytes(saved, bytes);

        string signal = Path.Combine(root, "release inherited lock");
        int pid = 0;
        UpdateService.InstallAsync(saved, release, () => Task.FromResult(closed = true),
            file => pid = InstallerProcess.Start(Assembly.GetExecutingAssembly().Location,
                "--hold-inherited-lock \"" + signal + "\"", file)).GetAwaiter().GetResult();
        using (var child = Process.GetProcessById(pid))
        {
            try
            {
                bool blocked = false;
                try { using (File.Open(saved, FileMode.Open, FileAccess.Write, FileShare.ReadWrite)) { } }
                catch (IOException) { blocked = true; }
                Check(closed && blocked && !child.HasExited, "installer owns lock after launcher releases its handle");
                UpdateService.CleanCache(root);
                Check(File.Exists(saved), "cache cleanup skips in-use installer");
            }
            finally
            {
                File.WriteAllText(signal, "done");
                Check(child.WaitForExit(10000), "lock holder exits normally");
            }
        }
        UpdateService.CleanCache(root);
        Check(!Directory.Exists(Path.GetDirectoryName(saved)), "finished or cancelled setup is cleaned on next launch");
        Console.WriteLine("Failed and cancelled saves, installer handoff and inherited file lock passed");
    }
}
