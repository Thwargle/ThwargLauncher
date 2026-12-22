using System;
using System.Collections.Generic;

using Decal.Adapter;

namespace ThwargFilter
{
    class LoginCharacterTools
    {
        private string zonename;
        int characterSlots;
        private bool written;
        private DateTime _requestDeadline = DateTime.UtcNow.AddSeconds(45);
        private string characterName = null;

        public List<Character> characters = null;

        internal void FilterCore_ServerDispatch(object sender, NetworkMessageEventArgs e)
        {
            if (e.Message.Type == 0xF658) // Zone Name
            {
                zonename = Convert.ToString(e.Message["zonename"]);
                log.WriteInfo("zonename (saved to GameRepo.Game): '{0}'", zonename);
                GameRepo.Game.SetAccount(zonename);
            }

            if (e.Message.Type == 0xF7E1) // Server Name
            {
                //Server Name retrieved from the server message, not used (unreliable in EMU)
                var server = Convert.ToString(e.Message["server"]);
                log.WriteInfo("server (saved to GameRepo.Game): '{0}'", server);
                GameRepo.Game.SetServer(server);
            }

            if (e.Message.Type == 0xF658) // Character List
            {
                characterSlots = Convert.ToInt32(e.Message["slotCount"]);

                characters = new List<Character>();

                MessageStruct charactersStruct = e.Message.Struct("characters");

                for (int i = 0; i < charactersStruct.Count; i++)
                {
                    int character = Convert.ToInt32(charactersStruct.Struct(i)["character"]);
                    string name = Convert.ToString(charactersStruct.Struct(i)["name"]);
                    int deleteTimeout = Convert.ToInt32(charactersStruct.Struct(i)["deleteTimeout"]);

                    characters.Add(new Character(character, name, deleteTimeout));
                    log.WriteInfo(character.ToString() + " " + name + " " + deleteTimeout.ToString());
                }

                characters.Sort((a, b) => String.Compare(a.Name, b.Name, StringComparison.Ordinal));
            }
            if (!written)
            {
                if (GameRepo.Game.Server != "" && zonename != null && characters != null)
                {
                    CharacterBook.WriteCharacters(ServerName: GameRepo.Game.Server, zonename: zonename, characters: characters);
                    Heartbeat.LaunchHeartbeat();
                    written = LaunchControl.ActiveRequest != null || DateTime.UtcNow >= _requestDeadline;
                }
            }
            if (CoreManager.Current.CharacterFilter.Name != characterName)
            {
                GameRepo.Game.SetCharacter(CoreManager.Current.CharacterFilter.Name);
                Heartbeat.RecordCharacterName(CoreManager.Current.CharacterFilter.Name);
                characterName = CoreManager.Current.CharacterFilter.Name;
            }
        }

        public bool LoginCharacter(int id)
        {
            for (int i = 0; i < characters.Count; i++)
            {
                if (characters[i].Id == id)
                    return LoginByIndex(i);
            }

            return false;
        }

        public bool LoginCharacter(string name)
        {
            for (int i = 0; i < characters.Count; i++)
            {
                if (String.Compare(characters[i].Name, name, StringComparison.OrdinalIgnoreCase) == 0)
                    return LoginByIndex(i);
            }

            return false;
        }

        private const int XPixelOffset = 121;
        private const int YTopOfBox = 209;
        private const int YBottomOfBox = 532;

        public bool LoginByIndex(int index)
        {
            if (index >= characters.Count)
                return false;

            float characterNameSize = (YBottomOfBox - YTopOfBox) / (float)characterSlots;

            int yOffset = (int)(YTopOfBox + (characterNameSize / 2) + (characterNameSize * index));

            // Select the character
            Filter.Shared.PostMessageTools.SendMouseClick(XPixelOffset, yOffset);

            // Click the Enter button
            Filter.Shared.PostMessageTools.SendMouseClick(0x015C, 0x0185);

            log.WriteInfo("LoginCharacterTools.LoginByIndex");

            return true;
        }
    }
}
