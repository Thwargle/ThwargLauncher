using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using GenericSettingsFile;

namespace ThwargFilter.Channels
{
    class CommandWriter
    {
        public const string MASTER_FILE_VERSION = "1.3";
        public const string MASTER_FILE_VERSION_COMPAT = "1";

        public void WriteCommandsToFile(CommandSet cmdset, string filepath)
        {
            var contents = WriteCommandsToString(cmdset);
            WriteTextToFile(contents, filepath);
        }
        internal static bool RequiresExtendedFormat(string text)
        {
            return text.IndexOfAny(new[] { '\r', '\n' }) >= 0 || (text.Contains("'") && text.Contains("\""));
        }
        private string WriteCommandsToString(CommandSet cmdset)
        {
            using (var stream = new StringWriter())
            {
                DateTime timestampUtc = DateTime.UtcNow;
                stream.WriteLine("FileVersion:{0}", MASTER_FILE_VERSION);
                stream.WriteLine("Timestamp=TimeUtc:'{0:o}'", timestampUtc);
                stream.WriteLine("AcknowledgementUtc:{0:o}", DateTime.SpecifyKind(cmdset.Acknowledgement, DateTimeKind.Unspecified));
                stream.WriteLine("CommandCount:{0}", cmdset.Commands.Count);
                for (int i = 0; i < cmdset.Commands.Count; ++i)
                {
                    Command cmd = cmdset.Commands[i];
                    string text = cmd.CommandString;
                    // Keep the original terminal CommandString for 1.x peers. Mixed
                    // quotes or line breaks require the optional 1.3 payload.
                    // Preserve occurrence-based delivery across a 1.2 -> 1.3 sender
                    // restart. Older parsers still read the terminal CommandString.
                    string data = cmd.LegacyTimestamp ? "LegacyTime:'1' " : "";
                    if (RequiresExtendedFormat(text))
                    {
                        data += "Data:'" + Convert.ToBase64String(Encoding.UTF8.GetBytes(text)) + "' ";
                        text = "";
                    }
                    string quote = text.Contains("'") ? "\"" : "'";
                    stream.WriteLine("Command{0}=TimeStampUtc:'{1:o}' {2}CommandString:{3}{4}{3}",
                        i + 1, cmd.TimeStampUtc, data, quote, text);
                }
                return stream.ToString();
            }
        }
        private static DateTime ParseUtc(string text)
        {
            // Older filters wrote UTC wall time with no zone suffix.
            return DateTime.Parse(text, null, System.Globalization.DateTimeStyles.AssumeUniversal |
                System.Globalization.DateTimeStyles.AdjustToUniversal);
        }
        private static void WriteTextToFile(string contents, string filepath)
        {
            using (var file = File.Open(filepath, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                using (var outstr = new StreamWriter(file, Encoding.UTF8))
                {
                    outstr.Write(contents);
                }
            }
        }
        public CommandSet ReadCommandsFromFile(string filepath, bool recovering = false, bool allowIdleVersion = false)
        {
            try
            {
                if (!File.Exists(filepath))
                {
                    return null;
                }
                var settings = new SettingsFileLoader().ReadSettingsFile(filepath);
                string fileVersion = SettingHelpers.GetSingleStringValue(settings, "FileVersion");
                if (!fileVersion.StartsWith(MASTER_FILE_VERSION_COMPAT))
                {
                    log.WriteError(
                        "Incompatible command file, version: {0}",
                        fileVersion);
                    return null;
                }
                DateTime timestamp = settings.GetValue("Timestamp").GetUtcDateParam("TimeUtc");
                if (DateTime.UtcNow - timestamp > TimeSpan.FromHours(1))
                {
                    // A running idle peer may not write another snapshot until
                    // it receives traffic. Only its wire version remains usable.
                    if (!allowIdleVersion) return null;
                    return new CommandSet(new Command[0], DateTime.MinValue)
                    {
                        WrittenUtc = timestamp,
                        SupportsExtendedCommands = fileVersion == MASTER_FILE_VERSION,
                        Expired = true
                    };
                }
                DateTime acknowledgement = ParseUtc(SettingHelpers.GetSingleStringValue(settings, "AcknowledgementUtc"));
                int ncmds = SettingHelpers.GetSingleIntValue(settings, "CommandCount");
                List<Command> cmdlist = new List<Command>(ncmds);
                for (int i = 0; i < ncmds; ++i)
                {
                    string key = string.Format("Command{0}", i + 1);
                    var cmdData = settings.GetValue(key);
                    DateTime time = ParseUtc(cmdData.GetStringParam("TimeStampUtc"));
                    string cmdString = cmdData.Parameters.ContainsKey("Data")
                        ? Encoding.UTF8.GetString(Convert.FromBase64String(cmdData.GetStringParam("Data")))
                        : cmdData.GetStringParam("CommandString");
                    var cmd = new Command(time, cmdString)
                    {
                        LegacyTimestamp = fileVersion != MASTER_FILE_VERSION || cmdData.Parameters.ContainsKey("LegacyTime")
                    };
                    cmdlist.Add(cmd);
                }

                return new CommandSet(cmdlist, acknowledgement)
                {
                    WrittenUtc = timestamp,
                    SupportsExtendedCommands = fileVersion == MASTER_FILE_VERSION
                };
            }
            catch (Exception exc)
            {
                // Never replace a pending snapshot because a concurrent writer has it locked.
                if (recovering && (exc is IOException || exc is UnauthorizedAccessException)) throw;
                log.WriteError("Exception reading command file: {0}", exc);
                return null;
            }
        }
    }
}
