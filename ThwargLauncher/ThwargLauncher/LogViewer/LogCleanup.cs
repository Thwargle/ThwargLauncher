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
        private readonly List<FileInfo> _files = new List<FileInfo>();
        private readonly string _folder = FileLocations.AppLogsFolder;
        private readonly DateTime _cutoffUtc;
        internal int Count => _files.Count;
        internal int LauncherCount { get; private set; }
        internal long LauncherBytes { get; private set; }
        internal long TotalBytes { get; private set; }

        private LogCleanup(DateTime nowUtc) { _cutoffUtc = nowUtc.AddDays(-2); }

        // Both writers close the file between messages. A quiet process can
        // still be using a log even when no handle is currently open.
        private static HashSet<int> RunningIds()
        {
            var ids = new HashSet<int>();
            foreach (var process in Process.GetProcesses())
                using (process) ids.Add(process.Id);
            return ids;
        }

        private static bool IsLogFolder(DirectoryInfo folder)
        {
            return folder.Exists && (folder.Attributes & FileAttributes.ReparsePoint) == 0;
        }

        private bool Eligible(FileInfo file, HashSet<int> running)
        {
            var match = LogName.Match(file.Name);
            int pid;
            return match.Success && int.TryParse(match.Groups[2].Value, out pid) && !running.Contains(pid) &&
                file.Exists && (file.Attributes & (FileAttributes.ReadOnly | FileAttributes.ReparsePoint)) == 0 &&
                file.LastWriteTimeUtc < _cutoffUtc;
        }

        internal static LogCleanup Scan(DateTime nowUtc)
        {
            var batch = new LogCleanup(nowUtc);
            var folder = new DirectoryInfo(batch._folder);
            if (!IsLogFolder(folder)) return batch;
            var running = RunningIds();
            foreach (var file in folder.EnumerateFiles("*_log.txt", SearchOption.TopDirectoryOnly))
            {
                if (!batch.Eligible(file, running)) continue;
                batch._files.Add(file);
                batch.TotalBytes += file.Length;
                if (file.Name.StartsWith("ThwargLauncher-", StringComparison.OrdinalIgnoreCase))
                {
                    ++batch.LauncherCount;
                    batch.LauncherBytes += file.Length;
                }
            }
            return batch;
        }

        internal int DeleteConfirmed(out long removedBytes)
        {
            int removed = 0;
            removedBytes = 0;
            var running = RunningIds();
            var folder = new DirectoryInfo(_folder);
            foreach (var original in _files)
            {
                try
                {
                    folder.Refresh();
                    if (!IsLogFolder(folder)) break;
                    var file = new FileInfo(original.FullName);
                    if (!Eligible(file, running)) continue;
                    // Keep writers out between the final metadata check and deletion.
                    using (File.Open(file.FullName, FileMode.Open, FileAccess.Read, FileShare.Delete))
                    {
                        file.Refresh();
                        if (!Eligible(file, running) || file.Length != original.Length ||
                            file.CreationTimeUtc != original.CreationTimeUtc ||
                            file.LastWriteTimeUtc != original.LastWriteTimeUtc) continue;
                        file.Delete();
                    }
                    ++removed;
                    removedBytes += original.Length;
                }
                catch (IOException) { } // Locked, moved or removed by another instance.
                catch (UnauthorizedAccessException) { }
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
