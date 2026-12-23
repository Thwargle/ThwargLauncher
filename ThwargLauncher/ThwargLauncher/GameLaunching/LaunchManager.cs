using System;
using System.Diagnostics;
using System.ComponentModel;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace ThwargLauncher
{
    /// <summary>
    /// Called on worker thread
    /// </summary>
    class LaunchManager
    {
        public class LaunchManagerResult
        {
            public bool Success;
            public int ProcessId;
            public IntPtr Hwnd;
        }
        public delegate void ReportStatusHandler(GameStatusNotice statusNotice, LaunchItem launchItem);
        public event ReportStatusHandler ReportStatusEvent;
        private void ReportStatus(GameStatusNotice statusNotice, LaunchItem launchItem)
        {
            if (ReportStatusEvent == null) { return; }
            ReportStatusEvent(statusNotice, launchItem);
        }

        private string _launcherLocation;
        private LaunchItem _launchItem;
        private readonly Action<Process> _processStarted;

        public LaunchManager(string launcherLocation, LaunchItem launchItem, Action<Process> processStarted)
        {
            _launcherLocation = launcherLocation;
            _launchItem = launchItem;
            _processStarted = processStarted;

        }
        public LaunchManagerResult LaunchGameHandlingDelaysAndTitles(BackgroundWorker worker, Func<bool> killOnCancel)
        {
            var result = new LaunchManagerResult();
            if (worker.CancellationPending)
            {
                return result;
            }

            GameLaunchResult gameLaunchResult = null;

            ReportStatus(GameStatusNotice.CreateWaiting("Launching"), _launchItem);

            var launcher = new GameLauncher();
            launcher.ProcessStarted += _processStarted;
            launcher.ReportGameStatusEvent += (o) => { ReportStatus(o, _launchItem); };
            launcher.StopLaunchEvent += (o, eventArgs) => { return worker.CancellationPending; };
            try
            {
                var finder = new ThwargUtils.WindowFinder();
                string launcherPath = GetLaunchItemLauncherLocation(_launchItem);
                gameLaunchResult = WithPreferences(Configuration.UserPreferencesFile, _launchItem.CustomPreferencePath,
                    () => launcher.LaunchGameClient(launcherPath, _launchItem, killOnCancel),
                    () => worker.CancellationPending);
                if (!gameLaunchResult.Success)
                {
                    return result;
                }
                var regex = GetGameWindowCaptionRegex();
                if (regex != null)
                {
                    IntPtr hwnd = finder.FindWindowByCaptionAndProcessId(regex, newWindow: true, processId: gameLaunchResult.ProcessId);
                    if (hwnd != IntPtr.Zero)
                    {
                        result.Hwnd = hwnd;
                        string newGameTitle = GetNewGameTitle(_launchItem);
                        if (!string.IsNullOrEmpty(newGameTitle))
                        {
                            Logger.WriteDebug("Found hwnd: " + newGameTitle);
                            finder.SetWindowTitle(hwnd, newGameTitle);
                        }
                    }
                    else
                    {
                        Logger.WriteDebug("Unable to find hwnd");
                    }
                }
            }
            catch (OperationCanceledException) when (worker.CancellationPending)
            {
                return result;
            }
            catch (Exception exc)
            {
                var statusNotice = GameStatusNotice.CreateFailure("Exception launching game launcher: " + exc.Message);
                ReportStatus(statusNotice, _launchItem);
                return result;
            }
            if (gameLaunchResult != null && gameLaunchResult.Success)
            {
                result.Success = true;
                result.ProcessId = gameLaunchResult.ProcessId;
            }
            return result;
        }
        private static Regex GetGameWindowCaptionRegex()
        {
            string gameCaptionPattern = ConfigSettings.GetConfigString("GameCaptionPattern", null);
            if (gameCaptionPattern != null)
            {
                var regex = new System.Text.RegularExpressions.Regex(gameCaptionPattern);
                return regex;
            }
            else
            {
                return null;
            }
        }
        // The full path is stable across process restarts and file replacements.
        // Hash it to keep Windows object names short and free of path separators.
        private static string PreferenceName(string target)
        {
            using (var hash = SHA256.Create())
                return @"Global\ThwargLauncher.Preferences." +
                    BitConverter.ToString(hash.ComputeHash(Encoding.UTF8.GetBytes(target.ToUpperInvariant())));
        }

        private static void CheckPreferenceWait(Stopwatch elapsed, Func<bool> cancelled)
        {
            if (cancelled != null && cancelled()) throw new OperationCanceledException();
            if (elapsed.Elapsed >= TimeSpan.FromMinutes(2))
                throw new TimeoutException("Timed out waiting for another launch to finish using game preferences.");
        }

        private static void EnterPreferences(Mutex gate, Stopwatch elapsed, Func<bool> cancelled)
        {
            while (true)
            {
                CheckPreferenceWait(elapsed, cancelled);
                try { if (gate.WaitOne(100)) return; }
                catch (AbandonedMutexException)
                {
                    // Windows transferred ownership. Recheck the recovery files
                    // under the mutex just as for a normal acquisition.
                    return;
                }
            }
        }

        private static void WaitForOrdinaryLaunches(string name, Stopwatch elapsed, Func<bool> cancelled)
        {
            // The mutex prevents new readers from joining. Each ordinary launch
            // owns one handle, so even a process exit releases its share. Never
            // keep the probe handle open while waiting for the last reader.
            EventWaitHandle readers;
            while (EventWaitHandle.TryOpenExisting(name, out readers))
            {
                readers.Dispose();
                CheckPreferenceWait(elapsed, cancelled);
                Thread.Sleep(100);
            }
        }

        internal static T WithPreferences<T>(string target, string custom, Func<T> launch, Func<bool> cancelled = null)
        {
            target = Path.GetFullPath(target);
            string folder = Path.GetDirectoryName(target);
            string baseline = Path.Combine(folder, Path.GetFileName(Configuration.UserPreferencesBaseFile));
            string previous = target + ".pre-upgrade";
            bool useCustom = !string.IsNullOrEmpty(custom) &&
                !string.Equals(target, Path.GetFullPath(custom), StringComparison.OrdinalIgnoreCase);

            string name = PreferenceName(target);
            string readers = name + ".Readers";
            var elapsed = Stopwatch.StartNew();
            EventWaitHandle ordinary;
            using (var gate = new Mutex(false, name))
            {
                EnterPreferences(gate, elapsed, cancelled);
                try
                {
                    // Check only after admission: an earlier launch may have died
                    // while swapping the INI, or failed to restore its original.
                    bool exclusive = useCustom || File.Exists(target + OriginalSuffix) || File.Exists(target + AbsentSuffix) ||
                        (File.Exists(baseline) && !File.Exists(previous));
                    if (exclusive) WaitForOrdinaryLaunches(readers, elapsed, cancelled);
                    CheckPreferenceWait(elapsed, cancelled);
                    if (exclusive)
                    {
                        if (useCustom) Directory.CreateDirectory(folder);
                        RestorePreferences(target, recovering: true);
                        if (File.Exists(baseline) && !File.Exists(previous))
                            MigratePreferences(target, baseline, previous);
                        if (useCustom) return LaunchWithOverride(target, custom, launch);
                    }

                    // Publish this reader before releasing the mutex. The named
                    // event's lifetime, not its signal state, tracks active readers.
                    ordinary = new EventWaitHandle(false, EventResetMode.ManualReset, readers);
                }
                finally { gate.ReleaseMutex(); }
            }
            using (ordinary) return launch();
        }

        private static void MigratePreferences(string target, string baseline, string previous)
        {
            // 7.4 left the last custom INI in place. Keep that file as both
            // a recovery copy and the marker that the base was applied once.
            string copy = target + "." + Guid.NewGuid().ToString("N");
            try
            {
                File.Copy(baseline, copy);
                File.SetAttributes(copy, FileAttributes.Normal);
                if (File.Exists(target)) File.Replace(copy, target, previous);
                else
                {
                    File.Move(copy, target);
                    File.Copy(target, previous);
                }
            }
            finally { if (File.Exists(copy)) File.Delete(copy); }
        }

        // Fixed sibling files make an interrupted swap recoverable across processes.
        private const string OriginalSuffix = ".thwarg-original";
        private const string AbsentSuffix = ".thwarg-absent";

        private static void RestorePreferences(string target, bool recovering)
        {
            string original = target + OriginalSuffix;
            string absent = target + AbsentSuffix;
            // Keep any edits made after the original restore failed.
            string displaced = recovering ? target + ".interrupted-" + Guid.NewGuid().ToString("N") : null;
            for (int attempt = 0; ; ++attempt)
            {
                try
                {
                    if (File.Exists(original))
                    {
                        if (File.Exists(target)) File.Replace(original, target, displaced);
                        else File.Move(original, target);
                    }
                    else if (File.Exists(absent))
                    {
                        if (recovering && File.Exists(target)) File.Move(target, displaced);
                        else File.Delete(target);
                        File.Delete(absent);
                    }
                    return;
                }
                catch (IOException ex)
                {
                    if (attempt >= 10)
                        throw new IOException("Could not restore game preferences. Close any programs using " +
                            target + " and retry the launch. The launcher will retry restoration first.", ex);
                    System.Threading.Thread.Sleep(50);
                }
            }
        }

        private static T LaunchWithOverride<T>(string target, string custom, Func<T> launch)
        {
            string temporary = target + "." + Guid.NewGuid().ToString("N");
            try
            {
                File.Copy(custom, temporary);
                File.SetAttributes(temporary, FileAttributes.Normal);
                if (File.Exists(target)) File.Replace(temporary, target, target + OriginalSuffix);
                else
                {
                    using (File.Open(target + AbsentSuffix, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { }
                    try { File.Move(temporary, target); }
                    catch
                    {
                        File.Delete(target + AbsentSuffix);
                        throw;
                    }
                }
                return launch();
            }
            finally
            {
                try { RestorePreferences(target, recovering: false); }
                finally { if (File.Exists(temporary)) File.Delete(temporary); }
            }
        }

        private string GetLaunchItemLauncherLocation(LaunchItem item)
        {
            if (!string.IsNullOrEmpty(item.CustomLaunchPath))
            {
                return item.CustomLaunchPath;
            }
            else
            {
                return _launcherLocation;
            }
        }
        private string GetNewGameTitle(LaunchItem launchItem)
        {
            string pattern = ConfigSettings.GetConfigString("NewGameTitle", "");
            if (launchItem.CharacterSelected == "None")
            {
                pattern = ConfigSettings.GetConfigString("NewGameTitleNoChar", "");
            }
            string alias = launchItem.Alias;
            if (string.IsNullOrEmpty(alias)) { alias = launchItem.AccountName; } // fall back to account if no alias
            pattern = pattern.Replace("%ALIAS%", alias);
            pattern = pattern.Replace("%ACCOUNT%", launchItem.AccountName);
            pattern = pattern.Replace("%SERVER%", launchItem.ServerName);
            if (launchItem.CharacterSelected != "None")
            {
                pattern = pattern.Replace("%CHARACTER%", launchItem.CharacterSelected);
            }
            return pattern;
        }
    }
}
