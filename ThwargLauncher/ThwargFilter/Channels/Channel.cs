using System;
using System.Collections.Generic;

namespace ThwargFilter.Channels
{
    /// <summary>
    /// A channel handles communication between a game and ThwargLauncher
    /// The channel maintains state about pending commands & acknowledgments
    /// in both directions
    /// The channel determines which direction is which via its member InGameDLL
    /// </summary>
    public class Channel
    {
        internal readonly object SyncRoot = new object();
        private DateTime _lastSentUtc;
        public static Channel MakeLauncherChannel(int processId)
        {
            return new Channel(dll: false, processId: processId);
        }
        public static Channel MakeLauncherChannel(int processId, DateTime startUtc)
        {
            return new Channel(false, processId, startUtc);
        }
        public static Channel MakeGameChannel()
        {
            using (var process = System.Diagnostics.Process.GetCurrentProcess())
                return new Channel(true, process.Id, process.StartTime.ToUniversalTime());
        }
        internal Channel(bool dll, int processId, DateTime startUtc = default(DateTime))
        {
            this.InGameDll = dll;
            this.ProcessId = processId;
            StartUtc = LastInboundProcessedUtc = startUtc;
            // Advertise the wire version even when there is no traffic to send.
            NeedsToWrite = true;
        }
        public readonly bool InGameDll;
        public readonly int ProcessId;
        private List<Command> OutboundCommands = new List<Command>();
        private List<Command> InboundCommands = new List<Command>();
        internal readonly DateTime StartUtc;
        internal bool StateLoaded;
        internal int LegacyCount;
        internal bool PeerSupportsExtended;
        internal DateTime LastPeerWriteUtc;
        internal DateTime LastAcknowledgement;
        public DateTime LastInboundProcessedUtc = DateTime.MinValue;
        public volatile bool NeedsToWrite = false;
        public System.IO.FileSystemWatcher FileWatcher = new System.IO.FileSystemWatcher();

        public bool HasOutboundCommands() { lock (SyncRoot) return OutboundCommands.Count > 0; }
        public IList<Command> GetOutboundCommands() { lock (SyncRoot) return OutboundCommands.ToArray(); }
        public bool HasInboundCommandCount() { lock (SyncRoot) return InboundCommands.Count > 0; }

        public void EnqueueOutbound(Command cmd)
        {
            if (!TryEnqueueOutbound(cmd)) throw new NotSupportedException(UnsupportedCommand);
        }
        public const string UnsupportedCommand =
            "Command was not sent. Mixed quotes or line breaks require an updated launcher and ThwargFilter. Wait for both to connect or update both.";

        public bool TryEnqueueOutbound(Command cmd)
        {
            lock (SyncRoot)
            {
                if (!PeerSupportsExtended && CommandWriter.RequiresExtendedFormat(cmd.CommandString)) return false;
                AppendOutbound(cmd);
                NeedsToWrite = true;
                return true;
            }
        }
        // Caller holds SyncRoot. The timestamp is the sequence key on the 1.x wire.
        private void AppendOutbound(Command cmd)
        {
            if (cmd.TimeStampUtc <= _lastSentUtc)
                cmd = new Command(_lastSentUtc.AddTicks(1), cmd.CommandString);
            _lastSentUtc = cmd.TimeStampUtc;
            OutboundCommands.Add(cmd);
        }

        internal void RestoreOutbound(CommandSet previous, DateTime acknowledged)
        {
            var queued = OutboundCommands;
            OutboundCommands = new List<Command>();
            _lastSentUtc = acknowledged;
            foreach (var cmd in previous.Commands)
            {
                if (cmd.TimeStampUtc <= acknowledged) continue;
                if (cmd.TimeStampUtc < StartUtc && (!cmd.LegacyTimestamp ||
                    cmd.TimeStampUtc.Ticks / TimeSpan.TicksPerSecond != StartUtc.Ticks / TimeSpan.TicksPerSecond)) continue;
                if (cmd.LegacyTimestamp)
                {
                    // Never turn repeated 1.2 timestamps into new 1.3 sequence
                    // numbers. The receiver may already have processed the prefix.
                    OutboundCommands.Add(cmd);
                    if (cmd.TimeStampUtc > _lastSentUtc) _lastSentUtc = cmd.TimeStampUtc;
                }
                else AppendOutbound(cmd);
            }
            // New commands can arrive before the first heartbeat.
            foreach (var cmd in queued) AppendOutbound(cmd);
        }

        public void EnqueueInbound(Command cmd)
        {
            lock (SyncRoot)
            {
                InboundCommands.Add(cmd);
            }
        }
        public Command DequeueInbound()
        {
            lock (SyncRoot)
            {
                if (InboundCommands.Count == 0) return null;
                var cmd = InboundCommands[0];
                InboundCommands.RemoveAt(0);
                return cmd;
            }
        }
        public void ProcessAcknowledgement(DateTime ackTimeUtc)
        {
            lock (SyncRoot)
            {
                if (OutboundCommands.RemoveAll(cmd => cmd.TimeStampUtc <= ackTimeUtc) > 0)
                    NeedsToWrite = true;
            }
        }
    }
}
