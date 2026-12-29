using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;

namespace ThwargLauncher
{
    // A session owns one process for its whole lifetime. Replacements start with
    // fresh IPC, window and character state. All lookups return current snapshots.
    class GameSessionMap
    {
        public event Action<GameSession> CommandsReceivedEvent;
        private readonly object _locker = new object();
        private readonly List<GameSession> _sessions = new List<GameSession>();

        // The monitor disposes a session's Process as it removes the session.
        // Wait for removal instead of dereferencing a possibly disposed snapshot.
        internal bool HasSessions { get { lock (_locker) return _sessions.Count != 0; } }

        public List<GameSession> GetAllGameSessions()
        {
            lock (_locker) return _sessions.ToList();
        }

        public GameSession GetGameSessionByProcessId(int processId)
        {
            lock (_locker) return _sessions.FirstOrDefault(s => s.ProcessId == processId);
        }

        public GameSession GetGameSessionByServerAccount(string serverName, string accountName)
        {
            lock (_locker)
                return _sessions.FirstOrDefault(s =>
                    string.Equals(s.ServerName, serverName, StringComparison.Ordinal) &&
                    string.Equals(s.AccountName, accountName, StringComparison.Ordinal));
        }

        public ServerAccountStatusEnum GetGameSessionStateByServerAccount(string serverName, string accountName)
        {
            return GetGameSessionByServerAccount(serverName, accountName)?.Status ?? ServerAccountStatusEnum.None;
        }

        public List<GameSession> GetGameSessionsByCharacterName(string characterName)
        {
            lock (_locker)
                return _sessions.Where(s => !string.IsNullOrEmpty(s.CharacterName) &&
                    string.Equals(s.CharacterName, characterName, StringComparison.OrdinalIgnoreCase)).ToList();
        }

        public GameSession StartLaunchingSession(LaunchItem item)
        {
            return StartLaunchingSession(item.ServerName, item.AccountName, manageClient: !item.IsSimpleLaunch);
        }

        public GameSession StartLaunchingSession(string serverName, string accountName, bool manageClient = false)
        {
            lock (_locker)
            {
                if (GetGameSessionByServerAccount(serverName, accountName) != null) return null;
                var session = new GameSession
                {
                    ServerName = serverName,
                    AccountName = accountName,
                    Recovery = manageClient ? new ClientRecovery() : null,
                    Status = ServerAccountStatusEnum.Starting
                };
                _sessions.Add(session);
                return session;
            }
        }

        public void BindProcess(GameSession session, Process process)
        {
            // Retain the original handle. Reopening by numeric PID later could
            // select an unrelated process after the client has exited.
            var handle = process.Handle;
            lock (_locker)
            {
                if (!_sessions.Contains(session) || session.Client != null || GetGameSessionByProcessId(process.Id) != null)
                    throw new InvalidOperationException("Client is already tracked or the launch was cancelled.");
                session.StartUtc = process.StartTime.ToUniversalTime();
                session.ProcessId = process.Id;
                session.ProcessStatusFilepath = ThwargFilter.FileLocations.GetGameHeartbeatFilepath(process.Id);
                session.Client = process;
            }
        }

        public void EndLaunchingSession(GameSession session)
        {
            lock (_locker)
            {
                if (session.Client == null) _sessions.Remove(session);
                else if (session.Status == ServerAccountStatusEnum.Starting)
                    session.Status = ServerAccountStatusEnum.Warning;
            }
        }

        public void StartSessionWatcher(GameSession session)
        {
            lock (_locker)
            {
                if (!_sessions.Contains(session)) return;
                var channel = session.GameChannel;
                if (channel == null)
                {
                    channel = ThwargFilter.Channels.Channel.MakeLauncherChannel(session.ProcessId, session.StartUtc);
                    channel.FileWatcher.Changed += (sender, e) => CommandsReceivedEvent?.Invoke(session);
                    session.GameChannel = channel;
                }
                var writer = new ThwargFilter.Channels.ChannelWriter();
                if (!writer.IsWatcherEnabled(channel)) writer.StartWatcher(channel);
            }
        }

        public bool Remove(GameSession session)
        {
            lock (_locker)
            {
                if (!_sessions.Remove(session)) return false;
                session.Status = ServerAccountStatusEnum.None;
            }
            session.GameChannel?.FileWatcher.Dispose();
            session.Client?.Dispose();
            return true;
        }
    }
}
