using System;
using System.Globalization;
using System.IO;
using System.Collections.Generic;

namespace ThwargFilter.Channels
{
    /// <summary>
    /// Read & write commands to & from disk
    /// For commands passed between ThwargLauncher application and the ThwargFilter dll inside the game
    /// This code is called both from ThwargFilter inside the game
    /// And from the ThwargLauncher application (which loads its own copy of ThwargFilter inside itself)
    /// </summary>
    public class ChannelWriter
    {
        // Store only the receive position, scoped to the direction and the actual
        // process start time. A launcher restart must not replay a client's file.
        private string ReceiptPath(Channel channel)
        {
            return Path.ChangeExtension(GetChannelInboundFilepath(channel), ".receipt");
        }

        private void LoadState(Channel channel)
        {
            if (channel.StateLoaded || channel.StartUtc == DateTime.MinValue) return;
            var path = ReceiptPath(channel);
            if (File.Exists(path))
            {
                var fields = File.ReadAllText(path).Split(' ');
                long start, stamp;
                int count;
                if (fields.Length == 3 && long.TryParse(fields[0], out start) && start == channel.StartUtc.Ticks &&
                    long.TryParse(fields[1], out stamp) && stamp > 0 && stamp <= DateTime.MaxValue.Ticks &&
                    int.TryParse(fields[2], out count) && count >= 0)
                {
                    channel.LastInboundProcessedUtc = new DateTime(stamp, DateTimeKind.Utc);
                    channel.LegacyCount = count;
                }
            }
            // The first heartbeat may advertise 1.3 before reading any commands.
            // Preserve a live process's unacknowledged batch across reconnects.
            var reader = new CommandWriter();
            var previous = reader.ReadCommandsFromFile(GetChannelOutboundFilepath(channel), recovering: true);
            if (previous != null && previous.WrittenUtc >= channel.StartUtc && previous.Commands.Count > 0)
            {
                var peer = reader.ReadCommandsFromFile(GetChannelInboundFilepath(channel), recovering: true);
                DateTime ack = peer != null && peer.WrittenUtc >= channel.StartUtc
                    ? peer.Acknowledgement : DateTime.MinValue;
                channel.RestoreOutbound(previous, ack);
            }
            channel.StateLoaded = true;
        }

        // A 1.2 sender retains fractional ticks in its pending list but writes only
        // whole seconds. Delay acknowledging that second until it has closed.
        private static DateTime Acknowledgement(Channel channel)
        {
            DateTime last = channel.LastInboundProcessedUtc;
            if (channel.LegacyCount == 0) return last;
            // A late poll of an old snapshot says nothing about commands queued
            // after that snapshot. Only the sender can close the second.
            DateTime end = last.AddTicks(TimeSpan.TicksPerSecond - 1);
            return channel.LastPeerWriteUtc > end ? end : last.AddTicks(-1);
        }

        public void WriteCommandsToFile(Channel channel)
        {
            lock (channel.SyncRoot)
            {
                channel.NeedsToWrite = true;
                LoadState(channel);
                var ack = Acknowledgement(channel);
                var batch = new CommandSet(channel.GetOutboundCommands(), ack);
                new CommandWriter().WriteCommandsToFile(batch, GetChannelOutboundFilepath(channel));
                channel.LastAcknowledgement = ack;
                channel.NeedsToWrite = false;
            }
        }
        public void ReadCommandsFromFile(Channel channel)
        {
            lock (channel.SyncRoot)
            {
                LoadState(channel);
                var batch = new CommandWriter().ReadCommandsFromFile(GetChannelInboundFilepath(channel),
                    allowIdleVersion: channel.StartUtc != DateTime.MinValue);
                if (batch == null || batch.WrittenUtc < channel.StartUtc) return;

                channel.PeerSupportsExtended = batch.SupportsExtendedCommands;
                if (batch.Expired) return;
                channel.ProcessAcknowledgement(batch.Acknowledgement);
                DateTime last = channel.LastInboundProcessedUtc;
                int count = channel.LegacyCount;
                int seen = 0;
                var pending = new List<Command>();
                foreach (var cmd in batch.Commands)
                {
                    DateTime stamp = cmd.TimeStampUtc;
                    if (!cmd.LegacyTimestamp)
                    {
                        if (stamp <= last) continue;
                        last = stamp;
                        count = 0;
                    }
                    else
                    {
                        // Legacy snapshots are cumulative. Count occurrences, not
                        // distinct strings, including commands in the startup second.
                        if (stamp < last && (last != channel.StartUtc ||
                            stamp.Ticks / TimeSpan.TicksPerSecond != last.Ticks / TimeSpan.TicksPerSecond)) continue;
                        if (stamp != last)
                        {
                            last = stamp;
                            seen = count = 0;
                        }
                        if (++seen <= count) continue;
                        count = seen;
                    }
                    pending.Add(cmd);
                }
                if (pending.Count > 0)
                {
                    if (channel.StartUtc != DateTime.MinValue)
                        AtomicFile.Write(ReceiptPath(channel), string.Format(CultureInfo.InvariantCulture,
                            "{0} {1} {2}", channel.StartUtc.Ticks, last.Ticks, count));
                    foreach (var cmd in pending) channel.EnqueueInbound(cmd);
                    channel.LastInboundProcessedUtc = last;
                    channel.LegacyCount = count;
                }
                channel.LastPeerWriteUtc = batch.WrittenUtc;
                if (Acknowledgement(channel) != channel.LastAcknowledgement)
                    channel.NeedsToWrite = true;
            }
        }
        public string GetChannelOutboundFilepath(Channel channel)
        {
            string prefix = (channel.InGameDll ? "outcmds" : "incmds");
            string filename = string.Format("{0}_{1}.txt", prefix, channel.ProcessId);
            string filepath = System.IO.Path.Combine(FileLocations.GetRunningFolder(), filename);
            return filepath;
        }
        public string GetChannelInboundFilepath(Channel channel)
        {
            string prefix = (!channel.InGameDll ? "outcmds" : "incmds");
            string filename = string.Format("{0}_{1}.txt", prefix, channel.ProcessId);
            string filepath = System.IO.Path.Combine(FileLocations.GetRunningFolder(), filename);
            return filepath;
        }
        public void StartWatcher(Channel channel)
        {
            var cmdfilepath = GetChannelInboundFilepath(channel);

            channel.FileWatcher.Path = System.IO.Path.GetDirectoryName(cmdfilepath);
            channel.FileWatcher.Filter = System.IO.Path.GetFileName(cmdfilepath);
            channel.FileWatcher.NotifyFilter = System.IO.NotifyFilters.LastWrite;
            channel.FileWatcher.EnableRaisingEvents = true;
        }
        public void StopWatcher(Channel channel)
        {
            if (channel != null)
            {
                channel.FileWatcher.EnableRaisingEvents = false;
            }
        }
        public bool IsWatcherEnabled(Channel channel)
        {
            return channel.FileWatcher.EnableRaisingEvents;
        }
    }
}
