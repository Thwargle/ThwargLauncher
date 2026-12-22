using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using GenericSettingsFile;

namespace ThwargFilter
{
    public class LaunchControl
    {
        public class LaunchInfo
        {
            public const string MASTER_FILE_VERSION = "1.2";
            public const string MASTER_FILE_VERSION_COMPAT = "1";

            public bool IsValid;
            public string FileVersion;
            public DateTime LaunchTime;
            // ServerName...CharacterName are data from our launch file, or blank if we failed to find our launch file
            public string ServerName;
            public string AccountName;
            public string CharacterName;
        }
        public class LaunchResponse
        {
            public const string MASTER_FILE_VERSION = "1.3";
            public const string MASTER_FILE_VERSION_COMPAT = "1";

            public bool IsValid;
            public string FileVersion;
            public DateTime ResponseTime;
            public int ProcessId;
            public string ThwargFilterVersion;
            public string ServerNameReported;
        }
        public class HeartbeatResponse
        {
            public bool IsValid;
            public HeartbeatGameStatus Status = new HeartbeatGameStatus();
            public string LogFilepath;
        }
        public class ThwargFilterInfo
        {
            public string ThwargFilterPath;
            public string ThwargFilterVersion;
        }
        /// <summary>
        /// Called by ThwargLauncher
        /// </summary>
        /// <returns></returns>
        public static ThwargFilterInfo GetThwargFilterInfo()
        {
            var info = new ThwargFilterInfo();
            var assembly = System.Reflection.Assembly.GetExecutingAssembly();
            info.ThwargFilterVersion = assembly.GetName().Version.ToString();
            info.ThwargFilterPath = assembly.Location;
            return info;
        }
        /// <summary>
        /// Called by ThwargLauncher
        /// </summary>
        public static void RecordLaunchInfo(string serverName, string accountName, string characterName, DateTime timestampUtc)
        {
            string filepath = FileLocations.GetCurrentLaunchFilePath(ServerName: serverName, AccountName: accountName);
            WriteRequest(filepath, serverName, accountName, characterName, timestampUtc);
        }

        // The server's advertised name can differ from the launcher's display name.
        // Bind the additional request to this process instance, even if the PID is reused.
        public static string GetProcessRequestPath(int pid, long startUtcTicks)
        {
            return Path.Combine(Path.Combine(FileLocations.AppFolder, "LaunchFiles"),
                string.Format("process_{0}_{1}.txt", pid, startUtcTicks));
        }

        public static void RecordProcessLaunchInfo(int pid, long startUtcTicks, string serverName,
            string accountName, string characterName, DateTime timestampUtc)
        {
            WriteRequest(GetProcessRequestPath(pid, startUtcTicks), serverName, accountName, characterName, timestampUtc);
        }

        private static void WriteRequest(string filepath, string serverName, string accountName, string characterName, DateTime timestampUtc)
        {
            using (var file = new StringWriter())
            {
                file.WriteLine("FileVersion:{0}", LaunchInfo.MASTER_FILE_VERSION);
                file.WriteLine("Timestamp=TimeUtc:'{0:o}'", timestampUtc);
                file.WriteLine("ServerName:{0}", serverName);
                file.WriteLine("AccountName:{0}", accountName);
                file.WriteLine("CharacterName:{0}", characterName);
                AtomicFile.Write(filepath, file.ToString());
            }
        }
        public static LaunchInfo DebugGetLaunchInfo()
        {
            return GetLaunchInfo();
        }
        /// <summary>
        /// Called by ThwargFilter
        /// </summary>
        internal static LaunchInfo GetLaunchInfo()
        {
            var info = new LaunchInfo();
            try
            {
                string filepath;
                using (var process = System.Diagnostics.Process.GetCurrentProcess())
                    filepath = GetProcessRequestPath(process.Id, process.StartTime.ToUniversalTime().Ticks);
                bool bound = File.Exists(filepath);
                if (!bound)
                    filepath = FileLocations.GetCurrentLaunchFilePath(ServerName: GameRepo.Game.Server, AccountName: GameRepo.Game.Account);

                if (!File.Exists(filepath))
                {
                    log.WriteError("No launch file found: '{0}'", filepath);
                    return info;
                }
                var settings = (new SettingsFileLoader()).ReadSettingsFile(filepath);

                info.FileVersion = SettingHelpers.GetSingleStringValue(settings, "FileVersion");
                if (!info.FileVersion.StartsWith(LaunchInfo.MASTER_FILE_VERSION_COMPAT))
                {
                    throw new Exception(string.Format(
                        "Incompatible launch info file version: {0}",
                        info.FileVersion));
                }

                info.LaunchTime = settings.GetValue("Timestamp").GetDateParam("TimeUtc");
                TimeSpan maxLatency = TimeSpan.FromSeconds(bound ? 300 : 45);
                if (DateTime.UtcNow - info.LaunchTime >= maxLatency)
                {
                    log.WriteInfo("DateTime.UtcNow-'{0}', info.LaunchTime='{1}', maxLatency='{2}'", DateTime.UtcNow, info.LaunchTime, maxLatency);
                    log.WriteInfo("Launch file TimeUtc too old");
                    return info;
                }

                info.ServerName = SettingHelpers.GetSingleStringValue(settings, "ServerName");
                info.AccountName = SettingHelpers.GetSingleStringValue(settings, "AccountName");
                info.CharacterName = SettingHelpers.GetSingleStringValue(settings, "CharacterName");

                info.IsValid = true;
            }
            catch (Exception exc)
            {
                log.WriteError("GetLaunchInfo exception: {0}", exc);
            }
            return info;
        }
        /// <summary>
        /// Called by ThwargFilter
        /// </summary>
        internal static LaunchInfo ActiveRequest { get; set; }

        internal static void RecordLaunchResponse(DateTime timestampUtc)
        {
            var request = ActiveRequest ?? GetLaunchInfo();
            string filepath = FileLocations.GetCurrentLaunchResponseFilePath(
                request.IsValid ? request.ServerName : GameRepo.Game.Server,
                request.IsValid ? request.AccountName : GameRepo.Game.Account);
            using (var file = new StreamWriter(filepath, append: false))
            {
                int pid = System.Diagnostics.Process.GetCurrentProcess().Id;
                file.WriteLine("FileVersion:{0}", LaunchResponse.MASTER_FILE_VERSION);
                file.WriteLine("TimeUtc:{0:o}", timestampUtc);
                file.WriteLine("ProcessId:{0}", pid);
                file.WriteLine("ThwargFilterVersion:{0}", System.Reflection.Assembly.GetExecutingAssembly().GetName().Version);
                file.WriteLine("ServerNameReported:{0}", GameRepo.Game.Server);
            }
        }
        /// <summary>
        /// Called by ThwargLauncher
        /// </summary>
        public static LaunchResponse GetLaunchResponse(string ServerName, string AccountName, TimeSpan maxLatency)
        {
            var info = new LaunchResponse();
            try
            {
                string filepath = FileLocations.GetCurrentLaunchResponseFilePath(ServerName: ServerName, AccountName: AccountName);
                if (string.IsNullOrEmpty(filepath)) { return info; }
                if (!File.Exists(filepath)) { return info; }

                var settings = (new SettingsFileLoader()).ReadSettingsFile(filepath);

                info.FileVersion = SettingHelpers.GetSingleStringValue(settings, "FileVersion");
                if (!info.FileVersion.StartsWith(LaunchResponse.MASTER_FILE_VERSION_COMPAT))
                {
                    throw new Exception(string.Format(
                        "Incompatible launch response file version: {0}",
                        info.FileVersion));
                }

                info.ResponseTime = SettingHelpers.GetSingleDateTimeValue(settings, "TimeUtc");
                if (DateTime.UtcNow - info.ResponseTime.ToUniversalTime() >= maxLatency)
                {
                    return info;
                }
                info.ProcessId = SettingHelpers.GetSingleIntValue(settings, "ProcessId");
                info.ThwargFilterVersion = SettingHelpers.GetSingleStringValue(settings, "ThwargFilterVersion");
                info.ServerNameReported = SettingHelpers.GetSingleStringValue(settings, "ServerNameReported");

                info.IsValid = true;
            }
            catch (Exception exc)
            {
                log.WriteError("GetLaunchResponse exception: {0}", exc);
            }
            return info;
        }
        internal static void RecordHeartbeatStatus(string filepath, HeartbeatGameStatus status)
        {
            string contents = RecordHeartbeatStatusToString(status);
            AtomicFile.Write(filepath, contents);
        }
        // Called from thwargfilter
        private static string RecordHeartbeatStatusToString(HeartbeatGameStatus status)
        {
            using (var stream = new StringWriter())
            {
                DateTime startUtc;
                using (var process = System.Diagnostics.Process.GetCurrentProcess())
                    startUtc = process.StartTime.ToUniversalTime();
                TimeSpan span = DateTime.UtcNow - startUtc;
                stream.WriteLine("FileVersion:{0}", HeartbeatGameStatus.MASTER_FILE_VERSION);
                stream.WriteLine("ProcessStartUtcTicks:{0}", startUtc.Ticks);
                stream.WriteLine("UptimeSeconds:{0}", (int)span.TotalSeconds);
                stream.WriteLine("ServerName:{0}", status.ServerName);
                stream.WriteLine("AccountName:{0}", status.AccountName);
                stream.WriteLine("CharacterName:{0}", status.CharacterName);
                stream.WriteLine("LogFilepath:{0}", log.GetLogFilepath());
                stream.WriteLine("ProcessId:{0}", System.Diagnostics.Process.GetCurrentProcess().Id);
                stream.WriteLine("TeamList:{0}", status.TeamList);
                var assembly = System.Reflection.Assembly.GetExecutingAssembly();
                stream.WriteLine("ThwargFilterVersion:{0}", assembly.GetName().Version);
                stream.WriteLine("ThwargFilterFilePath:{0}", assembly.Location);
                stream.WriteLine("IsOnline:{0}", status.IsOnline);
                stream.WriteLine("LastServerDispatchSecondsAgo:{0}", status.LastServerDispatchSecondsAgo);
                stream.WriteLine("CurrentTimeLocal:{0}", DateTime.Now.ToString("o"));
                stream.WriteLine("CurrentTimeUtc:{0}", DateTime.UtcNow.ToString("o"));
                stream.WriteLine("CurrentExecutingAssembly:{0}", System.Reflection.Assembly.GetExecutingAssembly().Location);
                stream.WriteLine("ActualServerName:{0}", GameRepo.Game.Server);
                stream.WriteLine("ActualAccountName:{0}", GameRepo.Game.Account);
                stream.WriteLine("ActualCharacterName:{0}", GameRepo.Game.Character);
                var text = stream.ToString();
                return text;
            }
        }
        /// <summary>
        /// Called by ThwargLauncher
        /// </summary>
        public static string GetHeartbeatStatusFileVersion() { return HeartbeatGameStatus.MASTER_FILE_VERSION; }
        public static HeartbeatResponse GetHeartbeatStatus(string filepath)
        {
            var info = new HeartbeatResponse();
            try
            {
                if (string.IsNullOrEmpty(filepath)) { return info; }
                if (!File.Exists(filepath)) { return info; }

                var settings = (new SettingsFileLoader()).ReadSettingsFile(filepath);

                info.Status.FileVersion = SettingHelpers.GetSingleStringValue(settings, "FileVersion");
                if (!info.Status.FileVersion.StartsWith(HeartbeatGameStatus.MASTER_FILE_VERSION_COMPAT))
                {
                    throw new Exception(string.Format(
                        "Incompatible heartbeat status file version: {0}",
                        info.Status.FileVersion));
                }
                if (settings.ContainsKey("ProcessStartUtcTicks"))
                    info.Status.ProcessStartUtcTicks = long.Parse(SettingHelpers.GetSingleStringValue(settings, "ProcessStartUtcTicks"));
                info.Status.UptimeSeconds = SettingHelpers.GetSingleIntValue(settings, "UptimeSeconds");
                info.Status.ServerName = SettingHelpers.GetSingleStringValue(settings, "ServerName");
                info.Status.AccountName = SettingHelpers.GetSingleStringValue(settings, "AccountName");
                info.Status.CharacterName = SettingHelpers.GetSingleStringValue(settings, "CharacterName");
                info.LogFilepath = SettingHelpers.GetSingleStringValue(settings, "LogFilepath");
                info.Status.ProcessId = SettingHelpers.GetSingleIntValue(settings, "ProcessId");
                info.Status.TeamList = SettingHelpers.GetSingleStringValue(settings, "TeamList");
                info.Status.ThwargFilterVersion = SettingHelpers.GetSingleStringValue(settings, "ThwargFilterVersion");
                info.Status.ThwargFilterFilePath = SettingHelpers.GetSingleStringValue(settings, "ThwargFilterFilePath");
                info.Status.IsOnline = SettingHelpers.GetSingleBoolValue(settings, "IsOnline", false);
                info.Status.LastServerDispatchSecondsAgo = SettingHelpers.GetSingleIntValue(settings, "LastServerDispatchSecondsAgo");
                info.Status.ActualServerName = SettingHelpers.GetSingleStringValue(settings, "ActualServerName");
                info.Status.ActualAccountName = SettingHelpers.GetSingleStringValue(settings, "ActualAccountName");
                info.Status.ActualCharacterName = SettingHelpers.GetSingleStringValue(settings, "ActualCharacterName");

                info.IsValid = true;
            }
            catch (Exception exc)
            {
                log.WriteError("GetHeartbeatStatus exception: {0}", exc);
            }
            return info;
        }
        private class StringSetting { public bool IsValid; public string Value; }
        private static StringSetting ParseStringSetting(string line, string prefix)
        {
            var result = new StringSetting();
            if (BeginsWith(line, prefix))
            {
                string text = line.Substring(prefix.Length);
                result.IsValid = true;
                result.Value = text;
            }
            return result;
        }
        private class IntSetting { public bool IsValid; public int Value; }
        private static IntSetting ParseIntSetting(string line, string prefix)
        {
            var result = new IntSetting();
            var strret = ParseStringSetting(line, prefix);
            if (strret.IsValid)
            {
                string text = strret.Value;
                int value = 0;
                if (int.TryParse(text, out value))
                {
                    result.IsValid = true;
                    result.Value = value;
                }
            }
            return result;
        }
        private class DateTimeSetting { public bool IsValid; public DateTime Value; }
        private static DateTimeSetting ParseDateTimeSetting(string line, string prefix)
        {
            var result = new DateTimeSetting();
            var strret = ParseStringSetting(line, prefix);
            if (strret.IsValid)
            {
                string text = strret.Value;
                DateTime value = DateTime.MinValue;
                if (DateTime.TryParse(text, out value))
                {
                    result.IsValid = true;
                    result.Value = value;
                }
            }
            return result;
        }
        /// <summary>
        /// Line starts with specified prefix and has at least one character beyond it
        ///  (primarily used to Substring(prefix.Length) will not fail
        /// </summary>
        private static bool BeginsWith(string line, string prefix)
        {
            return line != null && line.StartsWith(prefix) && line.Length > prefix.Length;
        }
        public static string EncodeString(string text)
        {
            if (text == null) { return ""; }
            text = text.Replace("|", "|V");
            text = text.Replace("\"", "|Q");
            text = text.Replace(",", "|C");
            text = text.Replace("'", "|q");
            return text;
        }
        public static string DecodeString(string text)
        {
            if (text == null) { return ""; }
            text = text.Replace("|q", "'");
            text = text.Replace("|C", ",");
            text = text.Replace("|Q", "\"");
            text = text.Replace("|V", "|");
            return text;
        }
    }
}
