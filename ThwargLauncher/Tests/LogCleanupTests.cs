using System;
using System.Diagnostics;
using System.IO;
using System.Windows;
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
            batch = LogCleanup.Scan(now);
            File.AppendAllText(changed, "new");
            File.SetLastWriteTimeUtc(changed, old);
            File.SetLastWriteTimeUtc(touched, now);
            File.Delete(gone);
            using (File.Open(locked, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                Check(batch.DeleteConfirmed(out bytes) == 1 && bytes == 8 && !File.Exists(later),
                    "continue past changed, removed and locked files with accurate totals");
            foreach (string path in new[] { recent, exact, unrelated, invalid, nested, backup, active, changed, touched, locked })
                Check(File.Exists(path), "preserve log cleanup exclusion " + path);
            Console.WriteLine("Log retention, combined preview, opt-out and partial deletion checks passed");
        }
        finally
        {
            FileLocations.AppFolder = previous;
            Settings.Default.PromptToPurgeLogs = reminder;
        }
    }
}
