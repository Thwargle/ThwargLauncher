using System;
using System.IO;

namespace ThwargLauncher
{
    /// <summary>
    /// A method that subscribes to the central Logger instance, and records log messages to a file
    /// </summary>
    public class LogWriter
    {
        private object _locker = new object();
        private readonly string _filepath;
        public LogWriter(string filepath)
        {
            this._filepath = filepath;
            Initialize();
            WriteHeader();
        }
        public void Initialize()
        {
            Logger.Instance.MessageEvent += Logger_MessageEvent;
        }
        private void Logger_MessageEvent(Logger.LogLevel level, string msg)
        {
            string prefix = level == Logger.LogLevel.Error ? "* " : "  ";
            Append(file => file.WriteLine("{0:yyyy-MM-dd HH:mm:ss}: {1}{2}", DateTime.UtcNow, prefix, msg));
        }
        private void WriteHeader()
        {
            Append(file =>
            {
                file.WriteLine("Time (UTC): {0}", DateTime.UtcNow);
                var osInfo = new OsUtil.OperatingSystemInfo();
                file.WriteLine("OS: {0}", osInfo.getOSInfo());
                file.WriteLine("Culture: {0}", System.Globalization.CultureInfo.CurrentCulture.Name);
                file.WriteLine("AssemblyVer: {0}", System.Reflection.Assembly.GetEntryAssembly().GetName().Version);
            });
        }

        private void Append(Action<StreamWriter> write)
        {
            try
            {
                lock (_locker)
                using (var file = new StreamWriter(_filepath, append: true))
                    write(file);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                // Never send a file error back through the same logger. Other
                // subscribers still get the message and the next write retries.
                System.Diagnostics.Debug.WriteLine(ex.Message);
            }
        }
    }
}
