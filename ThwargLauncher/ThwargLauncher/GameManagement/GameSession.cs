using System;
using System.Collections.Generic;
using ThwargleStringExtensions;

namespace ThwargLauncher
{
    class GameSession
    {
        public string ServerName;
        public string AccountName;
        public volatile string CharacterName;
        public int ProcessId;
        public IntPtr WindowHwnd;
        public string WindowPlacementString;
        public volatile System.Diagnostics.Process Client;
        public DateTime StartUtc;
        public volatile bool SuppressRelaunch;
        public volatile bool Confirmed;
        // Only advanced launches owned by this launcher may be closed automatically.
        public ClientRecovery Recovery;
        public string ProcessStatusFilepath;
        public int UptimeSeconds = -1;
        public volatile ServerAccountStatusEnum Status = ServerAccountStatusEnum.None;
        public DateTime LastGoodStatusUtc = DateTime.MinValue;
        public ThwargFilter.Channels.Channel GameChannel;
        public bool hasRestoredWindowLocation = false;
        public void AssignTeamSetFromString(string teamlist)
        {
            if (teamlist == _teamList) { return; }
            _teamList = teamlist;
            _teamSet = ParseTeamSetFromString(_teamList);
        }
        public int TeamCount { get { return _teamSet.Count; } }
        public string TeamList { get { return _teamList; } }
        public bool HasAnyTeam(List<string> teams)
        {
            foreach (var teamName in teams)
            {
                if (_teamSet.Contains(teamName))
                {
                    return true;
                }
            }
            return false;
        }
        public string Description
        {
            get
            {
                return string.Format("id={0},srvr={1},acct={2},char={3}",
                    ProcessId,
                    ServerName.Limit(8),
                    AccountName.Limit(8),
                    CharacterName.Limit(8)
                    );
            }
        }
        
        // Implementation
        private string _teamList = ""; // last assigned
        private HashSet<string> _teamSet = new HashSet<string>();
        private static HashSet<string> ParseTeamSetFromString(string teamstring)
        {
            var teamset = new HashSet<string>();
            if (!string.IsNullOrEmpty(teamstring))
            {
                string[] teamNames = teamstring.Split(new char[] { ',' }, StringSplitOptions.RemoveEmptyEntries);
                foreach (string teamName in teamNames)
                {
                    teamset.Add(teamName);
                }
            }
            return teamset;
        }
    }
}
