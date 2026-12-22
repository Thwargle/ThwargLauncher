using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace ThwargLauncher
{
    /// <summary>
    /// The command manager listens for commands from running games and handles them
    /// Which means it also talks to running games, e.g., to broadcast commands
    /// It relies on the gameMonitor to communicate with games
    /// </summary>
    class CommandManager
    {
        private GameMonitor _gameMonitor;
        private GameSessionMap _gameSessionMap;

        public CommandManager(GameMonitor gameMonitor, GameSessionMap gameSessionMap)
        {
            if (gameMonitor == null) { throw new Exception("Null GameMonitor in CommandManager()"); }
            if (gameSessionMap == null) { throw new Exception("Null GameSessionMap in CommandManager()"); }

            _gameMonitor = gameMonitor;
            _gameSessionMap = gameSessionMap;

            StartHandling();
        }
        private void StartHandling()
        {
            _gameMonitor.GameCommandEvent += HandleGameCommandEvent;
            // TODO - should shut this down
        }
        public void StopHandling()
        {
            // TODO - ApplicationCoordinator should set up something to call this
            _gameMonitor.GameCommandEvent -= HandleGameCommandEvent;
        }
        internal void HandleGameCommandEvent(GameSession inboundGameSession, string command)
        {
            Logger.WriteInfo(string.Format(
                "Command received from {0}: {1}",
                inboundGameSession.Description, command));
            string commandString = "";
            if (IsCommandPrefix(command, "broadcast ", ref commandString))
            {
                HandleBroadcastCommand(inboundGameSession, commandString);
            }
            else if (IsCommandPrefix(command, "createteam ", ref commandString))
            {
                HandleCreateTeamCommand(inboundGameSession, commandString);
            }
            else if (eqstr(command, "killclient"))
            {
                HandleKillClientCommand(inboundGameSession, commandString);
            }
            else if (eqstr(command, "killallclients"))
            {
                HandleKillAllClientsCommand(commandString);
            }
            else if (IsCommandPrefix(command, "addlogincmdglobal ", ref commandString))
            {
                HandleAddLoginCmdCommand(inboundGameSession, commandString, global: true);
            }
            else if (IsCommandPrefix(command, "addlogincmd ", ref commandString))
            {
                HandleAddLoginCmdCommand(inboundGameSession, commandString);
            }
            else if (eqstr(command, "disablewindowposition"))
            {
                HandleDisableWindowPositionCommand(inboundGameSession, commandString);
            }
            else if (eqstr(command, "lockwindowposition"))
            {
                HandleLockWindowPositionCommand(inboundGameSession, commandString);
            }
            else if (eqstr(command, "unlockwindowposition"))
            {
                HandleUnlockWindowPositionCommand(inboundGameSession, commandString);
            }
        }
        private class TeamParsedCommand
        {
            private List<string> TeamNames = new List<string>();

        }
        private void HandleBroadcastCommand(GameSession inboundGameSession, string commandString)
        {
            if (string.IsNullOrWhiteSpace(commandString)) { return; }

            List<string> teamNames = FindTeamsSpecified(ref commandString);
            if (string.IsNullOrEmpty(commandString)) { return; }
            foreach (var gameSession in _gameSessionMap.GetAllGameSessions())
            {
                if (gameSession.GameChannel == null) { continue; }
                if (teamNames == null || gameSession.HasAnyTeam(teamNames))
                {
                    Logger.WriteInfo(string.Format(
                        "Sending command '{0}' to {1}",
                        commandString, gameSession.Description
                                            ));
                    SendGameCommand(gameSession, commandString);
                }
            }
        }
        private List<string> FindTeamsSpecified(ref string commandString)
        {
            string teamtok = null;
            if (TryProcessArg(ref commandString, "/t:", out teamtok))
            {
                return ParseTeamList(teamtok);
            }
            if (TryProcessArg(ref commandString, "/team:", out teamtok))
            {
                return ParseTeamList(teamtok);
            }
            return null;
        }
        private List<string> ParseTeamList(string teamtok)
        {
            if (string.IsNullOrWhiteSpace(teamtok))
            {
                Logger.WriteError("Expected a team name and broadcast message.");
                return new List<string>();
            }
            List<string> teamNames = teamtok.Split(new char[] { ',' }, StringSplitOptions.RemoveEmptyEntries).ToList();
            return teamNames;
        }
        private bool TryProcessArg(ref string commandString, string prefix, out string argstr)
        {
            argstr = null;
            if (!commandString.StartsWith(prefix)) { return false; }
            int pos = commandString.IndexOf(" ");
            if (pos == -1 || pos == commandString.Length - 1)
            {
                commandString = null;
                return true;
            }
            argstr = commandString.Substring(prefix.Length, pos - prefix.Length);
            commandString = commandString.Substring(pos + 1);
            if (string.IsNullOrWhiteSpace(commandString)) { argstr = null;  commandString = null; return true; }
            return true;
        }
        private void HandleKillClientCommand(GameSession inboundGameSession, string commandString)
        {
            // Currently no arguments to parse
            _gameMonitor.KillSessionAndNotify(inboundGameSession);
        }
        private void HandleKillAllClientsCommand(string commandString)
        {
            // Currently no arguments to parse
            _gameMonitor.KillAllSessionsAndNotify();
        }
        private void HandleDisableWindowPositionCommand(GameSession inboundGameSession, string commandString)
        {
            // Currently no arguments to parse
            _gameMonitor.DisableWindowPosition(inboundGameSession);
        }
        private void HandleLockWindowPositionCommand(GameSession inboundGameSession, string commandString)
        {
            // Currently no arguments to parse
            _gameMonitor.LockWindowPosition(inboundGameSession);
        }
        private void HandleUnlockWindowPositionCommand(GameSession inboundGameSession, string commandString)
        {
            // Currently no arguments to parse
            _gameMonitor.UnlockWindowPosition(inboundGameSession);
        }
        private string CmdQueueToString(Queue<string> cmds) { return string.Join("\r\n", cmds); }
        private void HandleAddLoginCmdCommand(GameSession session, string commandString, bool global = false)
        {
            if (string.IsNullOrWhiteSpace(commandString)) return;
            if (!global && string.IsNullOrEmpty(session.CharacterName))
            {
                Logger.WriteError("Cannot save a character command before login.");
                return;
            }
            var cmds = global ? ThwargFilter.LoginCommandsStorage.GetGlobalLoginCommands()
                : ThwargFilter.LoginCommandsStorage.GetLoginCommands(session.AccountName, session.ServerName, session.CharacterName);
            cmds.Commands.Enqueue(commandString);
            string text = CmdQueueToString(cmds.Commands);
            int wait = cmds.GetInternalWaitValue();
            if (global)
                ThwargFilter.LoginCommandsStorage.SetGlobalLoginCommands(text, wait);
            else
                ThwargFilter.LoginCommandsStorage.SetLoginCommands(session.AccountName, session.ServerName, session.CharacterName, text, wait);
        }
        private void HandleCreateTeamCommand(GameSession inboundGameSession, string commandString)
        {
            var args = ParseTokens(commandString).Distinct().ToList();
            if (args.Count == 0)
            {
                Logger.WriteError("Ignoring createteam command with no arguments");
                return;
            }
            if (args.Count == 1)
            {
                Logger.WriteError("Ignoring createteam command with one argument: " + args[0]);
                return;
            }
            string teamName = null;
            var sessions = new List<GameSession>();
            foreach (string argstr in args)
            {
                if (teamName == null)
                {
                    teamName = argstr;
                }
                else
                {
                    string charName = argstr;
                    sessions.AddRange(_gameSessionMap.GetGameSessionsByCharacterName(charName));
                }
            }
            foreach (var gameSession in sessions)
            {
                string joincmdstr = string.Format("/tf jointeam {0}", teamName);
                SendGameCommand(gameSession, joincmdstr);
            }
            Logger.WriteInfo(string.Format(
                "Implemented createteam by sending {0} jointeam commands",
                sessions.Count));
        }
        private string quote(string text)
        {
            if (string.IsNullOrEmpty(text)) { return "''"; }
            if (text[0] == '\'' || text[0] == '"')
            {
                return text;
            }
            else
            {
                return '\'' + text + '\'';
            }
        }
        private void SendGameCommand(GameSession gameSession, string cmdtext)
        {
            var filterCmd = new ThwargFilter.Channels.Command(DateTime.UtcNow, cmdtext);
            if (gameSession.GameChannel?.TryEnqueueOutbound(filterCmd) == false)
            {
                string warning = gameSession.Description + " " + ThwargFilter.Channels.Channel.UnsupportedCommand;
                Logger.WriteError(warning);
                System.Windows.Application.Current?.Dispatcher.BeginInvoke(new Action(() => MainWindow.ShowErrorMessage(warning)));
            }
        }
        public IList<string> ParseTokens(string text)
        {
            var oldPos = 0;
            int pos = -1;
            var items = new List<string>();
            while (true)
            {
                oldPos = pos + 1;
                if (oldPos >= text.Length)
                {
                    break;//last item and without value
                }
                if (text[oldPos] == '"')
                {
                    // jump to before quote
                    oldPos += 1;
                    pos = text.IndexOf('"', oldPos);
                    if (pos < oldPos)
                    {
                        Logger.WriteError("Missing closing quote in team command.");
                        return new List<string>();
                    }
                    items.Add(text.Substring(oldPos, pos - oldPos));
                }
                else if (text[oldPos] == '\'')
                {
                    // jump to before quote
                    oldPos += 1;
                    pos = text.IndexOf('\'', oldPos);
                    if (pos < oldPos)
                    {
                        Logger.WriteError("Missing closing quote in team command.");
                        return new List<string>();
                    }
                    items.Add(text.Substring(oldPos, pos - oldPos));
                }
                else if (text[oldPos] == ' ')
                {
                    ++pos; // ignore whitespace between tokens
                }
                else
                {
                    pos = text.IndexOf(' ', oldPos);
                    if (pos == -1)
                    {
                        items.Add(text.Substring(oldPos));
                        break;//no more items
                    }
                    items.Add(text.Substring(oldPos, pos - oldPos));
                }
            }
            return items;
        }
        public void TestParse()
        {
            TestParseLine("a b c", "[a], [b], [c]");
            TestParseLine("a bde c", "[a], [bde], [c]");
            TestParseLine("a 'b c'", "[a], [b c]");
            TestParseLine("a b 'c' \"alpha\"", "[a], [b], [c], [alpha]");

        }
        private void TestParseLine(string text, string expected)
        {
            var list = ParseTokens(text);
            string result = "[" + string.Join("], [", list.ToArray()) + "]";
            if (result != expected)
            {
                string msg = string.Format("TestParseLine({0}) != {1}", text, expected);
                throw new Exception(msg);
            }
        }
        private bool eqstr(string txt1, string txt2)
        {
            if (txt1 == null) { return txt2 == null; }
            if (txt2 == null) { return false; }
            bool same = (String.Compare(txt1, txt2, ignoreCase: true) == 0);
            return same;
        }
        private bool IsCommandPrefix(string line, string prefix, ref string command)
        {
            if (line.StartsWith(prefix))
            {
                if (line.Length > prefix.Length)
                {
                    command = line.Substring(prefix.Length, line.Length - prefix.Length);
                }
                else
                {
                    command = "";
                }
                return true;
            }
            else
            {
                return false;
            }
        }
    }
}
