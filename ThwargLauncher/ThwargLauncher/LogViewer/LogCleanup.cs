using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;
using ThwargFilter;

namespace ThwargLauncher
{
    // The confirmation and the delete operation share one snapshot. Never
    // expand the selection to include files that appeared while the user read it.
    internal sealed class LogCleanup
    {
        private static readonly Regex LogName = new Regex(
            @"\A(ThwargLauncher-|ThwargFilter_)([1-9][0-9]{0,9})_log\.txt\z",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        private readonly List<LogFileSnapshot> _files = new List<LogFileSnapshot>();
        private readonly string _folder = FileLocations.AppLogsFolder;
        private readonly DateTime _cutoffUtc;
        internal int Count => _files.Count;
        internal int LauncherCount { get; private set; }
        internal long LauncherBytes { get; private set; }
        internal long TotalBytes { get; private set; }

        private LogCleanup(DateTime nowUtc) { _cutoffUtc = nowUtc.AddDays(-2); }

        // Both writers close the file between messages. A quiet process can
        // still be using a log even when no handle is currently open.
        private sealed class ActiveLogs
        {
            private readonly HashSet<int> _ids = new HashSet<int>();
            private readonly HashSet<string> _names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            internal ActiveLogs()
            {
                foreach (var process in Process.GetProcesses())
                    using (process) _ids.Add(process.Id);

                // A custom path or an older filter's environment expansion can
                // put a different number in the filename. Protect the reported
                // name even if the filter is offline or its heartbeat has stalled.
                foreach (var path in Directory.EnumerateFiles(FileLocations.GetRunningFolder(), "game_*.txt"))
                {
                    int pid = FileLocations.GetProcessIdFromGameHeartbeatFilepath(Path.GetFileName(path));
                    if (pid <= 0 || !_ids.Contains(pid)) continue;
                    var heartbeat = LaunchControl.GetHeartbeatStatus(path);
                    if (!heartbeat.IsValid)
                    {
                        // Older filters hold an exclusive lock while updating.
                        System.Threading.Thread.Sleep(20);
                        heartbeat = LaunchControl.GetHeartbeatStatus(path);
                    }
                    if (!heartbeat.IsValid || string.IsNullOrWhiteSpace(heartbeat.LogFilepath))
                        throw new IOException("Could not verify a running client's log path. Please try again.");
                    _names.Add(Path.GetFileName(heartbeat.LogFilepath));
                }
            }

            internal bool IsInactive(string name)
            {
                var match = LogName.Match(name);
                int pid;
                return match.Success && int.TryParse(match.Groups[2].Value, out pid) &&
                    !_ids.Contains(pid) && !_names.Contains(name);
            }
        }

        private static bool IsLogFolder(DirectoryInfo folder)
        {
            return folder.Exists && (folder.Attributes & FileAttributes.ReparsePoint) == 0;
        }

        internal static LogCleanup Scan(DateTime nowUtc)
        {
            var batch = new LogCleanup(nowUtc);
            var folder = new DirectoryInfo(batch._folder);
            if (!IsLogFolder(folder)) return batch;
            var active = new ActiveLogs();
            foreach (var file in folder.EnumerateFiles("*_log.txt", SearchOption.TopDirectoryOnly))
            {
                if (file.LastWriteTimeUtc >= batch._cutoffUtc || !active.IsInactive(file.Name)) continue;
                var snapshot = LogFileSnapshot.Capture(file.FullName, batch._cutoffUtc);
                if (snapshot == null) continue;
                batch._files.Add(snapshot);
                batch.TotalBytes += snapshot.Length;
                if (file.Name.StartsWith("ThwargLauncher-", StringComparison.OrdinalIgnoreCase))
                {
                    ++batch.LauncherCount;
                    batch.LauncherBytes += snapshot.Length;
                }
            }
            return batch;
        }

        internal int DeleteConfirmed(out long removedBytes)
        {
            int removed = 0;
            removedBytes = 0;
            var active = new ActiveLogs();
            var folder = new DirectoryInfo(_folder);
            foreach (var original in _files)
            {
                folder.Refresh();
                if (!IsLogFolder(folder)) break;
                if (!active.IsInactive(Path.GetFileName(original.Path)) || !original.TryDelete()) continue;
                ++removed;
                removedBytes += original.Length;
            }
            return removed;
        }

        internal static string Files(int count) => count == 1 ? "1 file" : count.ToString("N0") + " files";

        internal static string Size(long bytes)
        {
            if (bytes < 1024) return bytes == 1 ? "1 byte" : bytes + " bytes";
            string[] units = { "KB", "MB", "GB", "TB" };
            double value = bytes / 1024d;
            int unit = 0;
            while (value >= 1024 && unit < units.Length - 1) { value /= 1024; ++unit; }
            return value.ToString("N1") + " " + units[unit];
        }
    }
}
