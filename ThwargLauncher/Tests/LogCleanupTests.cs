using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using ThwargFilter;
using ThwargLauncher;
using Settings = ThwargLauncher.Properties.Settings;

partial class RegressionTests
{
    static string CreateLog(string name, int size, DateTime written)
    {
        string path = Path.Combine(FileLocations.AppLogsFolder, name);
        File.WriteAllBytes(path, new byte[size]);
        File.SetLastWriteTimeUtc(path, written);
        return path;
    }

    static void TestLogCleanup()
    {
        string previous = FileLocations.AppFolder;
        bool reminder = Settings.Default.PromptToPurgeLogs;
        var shutdown = Application.Current.ShutdownMode;
        Application.Current.ShutdownMode = ShutdownMode.OnExplicitShutdown;
        FileLocations.AppFolder = Path.Combine(root, "Log cleanup");
        try
        {
            var now = DateTime.UtcNow.Date;
            var boundary = now.AddDays(-2);
            var old = boundary.AddSeconds(-1);
            Check(reminder && LogCleanup.Scan(now).Count == 0, "reminders default on, missing log directory is empty");
            Directory.CreateDirectory(Path.Combine(FileLocations.AppLogsFolder, "child"));
            var recent = CreateLog("ThwargLauncher-1000001_log.txt", 1, now);
            var exact = CreateLog("ThwargFilter_1000002_log.txt", 2, boundary);
            var unrelated = CreateLog("other_1000003_log.txt", 3, old);
            var invalid = CreateLog("ThwargFilter_custom_log.txt", 4, old);
            var nested = CreateLog(@"child\ThwargFilter_1000004_log.txt", 5, old);
            var backup = CreateLog("ThwargLauncher-1000005_log.txt.bak", 6, old);
            string active;
            using (var self = Process.GetCurrentProcess())
                active = CreateLog("ThwargFilter_" + self.Id + "_log.txt", 7, old);
            Check(LogCleanup.Scan(now).Count == 0, "strict 48 hour cutoff, top level, known names and inactive PIDs only");

            var launcher = CreateLog("ThwargLauncher-1000006_log.txt", 1024, old);
            var filter = CreateLog("ThwargFilter_1000007_log.txt", 2048, old);
            var batch = LogCleanup.Scan(now);
            Check(batch.Count == 2 && batch.LauncherCount == 1 && batch.LauncherBytes == 1024 &&
                batch.TotalBytes == 3072 && File.Exists(launcher) && File.Exists(filter), "one read-only preview of both writers");
            var dialog = new LogCleanupWindow(batch, false);
            Check(dialog.NoButton.IsDefault && dialog.NoButton.IsCancel && dialog.DoNotAsk.Visibility == Visibility.Visible &&
                dialog.Heading.Text == "Delete 2 old log files?" && dialog.TotalSize.Text == LogCleanup.Size(batch.TotalBytes),
                "one safe default, total count, size and opt-out");
            LogCleanupWindow.SetReminder(dialog, false);
            Check(!Settings.Default.PromptToPurgeLogs &&
                LogCleanupWindow.OfferAsync(dialog, false).GetAwaiter().GetResult() == null, "startup opt-out bypasses scan");
            LogCleanupWindow.SetReminder(dialog, true);
            Check(Settings.Default.PromptToPurgeLogs, "enable reminders again");
            dialog.Close();

            var later = CreateLog("ThwargFilter_1000008_log.txt", 8, old);
            long bytes;
            Check(batch.DeleteConfirmed(out bytes) == 2 && bytes == 3072 && !File.Exists(launcher) &&
                !File.Exists(filter) && File.Exists(later), "delete only confirmed snapshot and count recovered bytes");
            var changed = CreateLog("ThwargLauncher-1000009_log.txt", 9, old);
            var touched = CreateLog("ThwargFilter_1000010_log.txt", 10, old);
            var locked = CreateLog("ThwargFilter_1000011_log.txt", 11, old);
            var gone = CreateLog("ThwargFilter_1000012_log.txt", 12, old);
            var replaced = CreateLog("ThwargLauncher-1000013_log.txt", 13, old);
            var edited = CreateLog("ThwargFilter_1000014_log.txt", 13, old);
            var created = File.GetCreationTimeUtc(replaced);
            batch = LogCleanup.Scan(now);
            System.Threading.Thread.Sleep(30); // Advance past the Windows file timestamp tick.
            File.WriteAllText(edited, "edited notice");
            File.SetLastWriteTimeUtc(edited, old);
            var replacement = CreateLog("replacement.tmp", 13, old);
            File.WriteAllText(replacement, "other content");
            File.SetLastWriteTimeUtc(replacement, old);
            File.Replace(replacement, replaced, null);
            File.SetCreationTimeUtc(replaced, created);
            Check(new FileInfo(replaced).Length == 13 && File.GetLastWriteTimeUtc(replaced) == old &&
                File.GetCreationTimeUtc(replaced) == created, "replacement has identical preview metadata");
            File.AppendAllText(changed, "new");
            File.SetLastWriteTimeUtc(changed, old);
            File.SetLastWriteTimeUtc(touched, now);
            File.Delete(gone);
            using (File.Open(locked, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                Check(batch.DeleteConfirmed(out bytes) == 1 && bytes == 8 && !File.Exists(later),
                    "continue past changed, removed and locked files with accurate totals");
            foreach (string path in new[] { recent, exact, unrelated, invalid, nested, backup, active, changed, touched, locked })
                Check(File.Exists(path), "preserve log cleanup exclusion " + path);
            Check(File.ReadAllText(replaced) == "other content", "preserve replacement with a different file ID");
            Check(File.ReadAllText(edited) == "edited notice", "preserve an in-place edit with size and timestamp restored");
            TestReportedLogPaths(old);
            TestPurgeWithLockedLogger(old);
            Console.WriteLine("Log retention, active paths, file identity, opt-out and WPF purge checks passed");
        }
        finally
        {
            FileLocations.AppFolder = previous;
            Settings.Default.PromptToPurgeLogs = reminder;
            Application.Current.ShutdownMode = shutdown;
        }
    }

    static void TestReportedLogPaths(DateTime old)
    {
        using (var self = Process.GetCurrentProcess())
        {
            var previous = Environment.GetEnvironmentVariable("PID");
            try
            {
                Environment.SetEnvironmentVariable("PID", "1000021");
                Check(FileLocations.ExpandFilepath(@"%APPDATA%\ThwargFilter_%PID%_log.txt") ==
                    Path.Combine(root, "ThwargFilter_" + self.Id + "_log.txt"), "PID template wins over inherited variables");
            }
            finally { Environment.SetEnvironmentVariable("PID", previous); }

            foreach (bool legacy in new[] { false, true })
            {
                FileLocations.AppFolder = Path.Combine(root, legacy ? "Legacy log paths" : "Current log paths");
                Directory.CreateDirectory(FileLocations.AppLogsFolder);
                var active = CreateLog("ThwargFilter_1000021_log.txt", 7, old);
                var inactive = CreateLog("ThwargFilter_1000022_log.txt", 9, old);
                var snapshot = LogCleanup.Scan(DateTime.UtcNow);
                var file = FileLocations.GetGameHeartbeatFilepath(self.Id);
                WriteTestHeartbeat(file, new HeartbeatGameStatus {
                    AccountName = "user", ServerName = "Alias", IsOnline = true, CharacterName = "Hero" }, legacy);
                File.WriteAllLines(file, File.ReadAllLines(file).Select(line =>
                    line.StartsWith("LogFilepath:") ? "LogFilepath:" + active.ToUpperInvariant() : line));
                var updated = LogCleanup.Scan(DateTime.UtcNow);
                Check(snapshot.Count == 2 && updated.Count == 1 && updated.TotalBytes == 9,
                    "exclude live filter's reported filename even when its PID differs");
                long bytes;
                bool blocked = false;
                using (File.Open(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                {
                    try { snapshot.DeleteConfirmed(out bytes); }
                    catch (IOException) { blocked = true; }
                }
                Check(blocked && File.Exists(active) && File.Exists(inactive),
                    "defer deletion if a running filter's heartbeat is locked");
                File.SetLastWriteTimeUtc(file, old);
                Check(snapshot.DeleteConfirmed(out bytes) == 1 && bytes == 9 &&
                    File.Exists(active) && !File.Exists(inactive), "recheck quiet filter paths at confirmation");
            }
        }
    }

    static void TestPurgeWithLockedLogger(DateTime old)
    {
        FileLocations.AppFolder = Path.Combine(root, "Purge with locked logger");
        Directory.CreateDirectory(FileLocations.AppLogsFolder);
        string active = CreateLog(FileLocations.ExpandFilepath("ThwargLauncher-%PID%_log.txt"), 1, old);
        new LogWriter(active);
        File.SetLastWriteTimeUtc(active, old);
        string target = CreateLog("ThwargFilter_1000031_log.txt", 12, old);
        var owner = new LogViewerWindow(new LogViewerViewModel()) {
            WindowStartupLocation = WindowStartupLocation.Manual, Left = -32000, Top = -32000,
            ShowActivated = false, ShowInTaskbar = false, Opacity = 0 };
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(20) };
        var clock = Stopwatch.StartNew();
        bool confirmed = false;
        timer.Tick += (sender, args) => {
            var dialog = Application.Current.Windows.OfType<LogCleanupWindow>()
                .FirstOrDefault(w => w.IsVisible && w.Owner == owner);
            if (clock.Elapsed.TotalSeconds > 10)
            {
                if (dialog != null) dialog.Close();
                frame.Continue = false;
            }
            else if (dialog != null)
            {
                confirmed = true;
                dialog.YesButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            }
            else if (owner.PurgeLogsButton.IsEnabled) frame.Continue = false;
        };
        try
        {
            owner.Show();
            using (File.Open(active, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                owner.Dispatcher.BeginInvoke(new Action(() => {
                    timer.Start();
                    owner.PurgeLogsButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                }));
                Dispatcher.PushFrame(frame);
                Check(confirmed && owner.PurgeLogsButton.IsEnabled && owner.CleanupStatus.Text == "Deleted 1 file (12 bytes)." &&
                    !File.Exists(target) && File.Exists(active), "manual purge survives a locked current log");
                Logger.WriteError("error while locked");
            }
            Logger.WriteInfo("file logging resumed");
            Check(File.ReadAllText(active).Contains("file logging resumed"), "logger retries after the lock is released");
        }
        finally { timer.Stop(); owner.Close(); }
    }
}
