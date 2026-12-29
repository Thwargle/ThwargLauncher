using System;
using ThwargLauncher.GlobalResources;
using ThwargUtils;

namespace ThwargLauncher
{
    // One instance per advanced launch. Only the game monitor updates the
    // observations, and it retains the process reservation until actual exit.
    internal sealed class ClientRecovery
    {
        internal enum Failure { None, ConnectionTimeout, HungWindow, ServerOffline }

        private readonly Func<int, Failure> _checkWindows;
        private Failure _pending;
        private DateTime _firstSeenUtc;
        private DateTime _lastSeenUtc;
        private DateTime _firstWriteUtc;
        internal bool Requested { get; private set; }

        internal ClientRecovery(Func<int, Failure> checkWindows = null)
        {
            _checkWindows = checkWindows ?? WindowFinder.CheckClientWindows;
        }

        internal void Reset() { _pending = Failure.None; }

        private static bool Enabled(GameSession session)
        {
            return session.Status != ServerAccountStatusEnum.Starting &&
                session.Status != ServerAccountStatusEnum.None && !session.SuppressRelaunch &&
                !Globals.IsSimple && !Globals.NeverKillClients && Properties.Settings.Default.AutoRelaunch;
        }

        // Watcher callbacks can fire repeatedly in one tick. Require observations
        // separated in time and restart the grace period after sleep or a long gap.
        private bool Observe(Failure failure, DateTime nowUtc, DateTime writtenUtc)
        {
            if (failure == Failure.None)
            {
                Reset();
                return false;
            }
            var gap = nowUtc - _lastSeenUtc;
            _lastSeenUtc = nowUtc;
            if (_pending != failure || gap < TimeSpan.Zero || gap > TimeSpan.FromSeconds(10))
            {
                _pending = failure;
                _firstSeenUtc = nowUtc;
                _firstWriteUtc = writtenUtc;
                return false;
            }
            if (failure == Failure.ServerOffline && writtenUtc <= _firstWriteUtc) return false;
            return nowUtc - _firstSeenUtc >= TimeSpan.FromSeconds(failure == Failure.HungWindow ? 30 : 2);
        }

        internal bool TryRecover(GameSession session, GameSessionMap map, DateTime nowUtc,
            DateTime writtenUtc, ThwargFilter.HeartbeatGameStatus heartbeat)
        {
            if (Requested) return true;
            if (!Enabled(session))
            {
                Reset();
                return false;
            }

            Failure failure = Failure.None;
            if (heartbeat == null)
            {
                // A missing filter or stale heartbeat alone says nothing about
                // the health of a client. Require independent window evidence.
                failure = _checkWindows(session.ProcessId);
            }
            else if (!heartbeat.IsOnline)
            {
                // Both old and current filters can report the requested CharacterName
                // as soon as they click Enter. Only the actual name indicates login.
                string character = heartbeat.ActualCharacterName;
                if (!string.IsNullOrWhiteSpace(character) && character != "LoginNotComplete" && character != "None" &&
                    heartbeat.LastServerDispatchSecondsAgo > ConfigSettings.GetConfigInt("GameInteractionTimeoutSeconds", 120))
                    failure = Failure.ServerOffline;
                else if (_checkWindows(session.ProcessId) == Failure.ConnectionTimeout)
                    failure = Failure.ConnectionTimeout;
            }

            if (!Observe(failure, nowUtc, writtenUtc)) return false;
            // A filter may have resumed while inspecting windows. Recheck the
            // snapshot and use only the handle originally bound to this session.
            if (System.IO.File.GetLastWriteTimeUtc(session.ProcessStatusFilepath) != writtenUtc ||
                !Enabled(session) || map.GetGameSessionByProcessId(session.ProcessId) != session ||
                session.Client.HasExited)
            {
                Reset();
                return false;
            }
            session.Client.Kill();
            Requested = true;
            Logger.WriteInfo("Auto Relaunch closing PID {0} after {1}.", session.ProcessId, failure);
            return true;
        }
    }
}
