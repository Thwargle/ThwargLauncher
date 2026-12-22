using System;
using System.Collections.Generic;

using Filter.Shared;

using Decal.Adapter;

namespace ThwargFilter
{
    class AfterLoginCompleteMessageQueueManager
    {
        bool freshLogin;

        LoginCommands _loginCmds = new LoginCommands();
        bool sendingLastEnter;

        DateTime loginCompleteTime = DateTime.MaxValue;

        public void FilterCore_ClientDispatch(object sender, NetworkMessageEventArgs e)
        {
            if (e.Message.Type == 0xF7C8) // Enter Game
                freshLogin = true;

            if (freshLogin && e.Message.Type == 0xF7B1 && Convert.ToInt32(e.Message["action"]) == 0xA1) // Character Materialize (Any time is done portalling in, login or portal)
            {
                freshLogin = false;

                string characterName = GameRepo.Game.Character;
                if (string.IsNullOrEmpty(characterName))
                {
                    // Do not know why GameRepo.Game.Character is not yet populated, but it isn't
                    var launchInfo = LaunchControl.GetLaunchInfo();
                    if (launchInfo.IsValid)
                    {
                        characterName = launchInfo.CharacterName;
                    }
                }

                var request = LaunchControl.ActiveRequest;
                var persister = new LoginCommandPersister(
                    request == null ? GameRepo.Game.Account : request.AccountName,
                    request == null ? GameRepo.Game.Server : request.ServerName, characterName);

                log.WriteDebug("FilterCore_ClientDispatch: Character: '{0}'", GameRepo.Game.Character);

                _loginCmds = persister.ReadAndCombineQueues();

                if (_loginCmds.Commands.Count > 0)
                {
                    loginCompleteTime = DateTime.Now;

                    sendingLastEnter = false;
                    CoreManager.Current.RenderFrame += new EventHandler<EventArgs>(Current_RenderFrame);
                }
            }
        }

        void Current_RenderFrame(object sender, EventArgs e)
        {
            try
            {
                if (DateTime.Now.Subtract(TimeSpan.FromMilliseconds(_loginCmds.WaitMillisencds)) < loginCompleteTime)
                    return;

                if (_loginCmds.Commands.Count == 0 && sendingLastEnter == false)
                {
                    CoreManager.Current.RenderFrame -= new EventHandler<EventArgs>(Current_RenderFrame);
                    return;
                }

                bool useMagToolsStyle = true;

                if (useMagToolsStyle)
                {
                    string cmd = _loginCmds.Commands.Dequeue();
                    DecalProxy.DispatchChatToBoxWithPluginIntercept(cmd);
                }
                else
                {
                    if (sendingLastEnter)
                    {
                        PostMessageTools.SendEnter();
                        sendingLastEnter = false;
                    }
                    else
                    {
                        PostMessageTools.SendEnter();
                        string cmd = _loginCmds.Commands.Dequeue();
                        // The game is losing the first character of our commands
                        // So deliberately send a space at the start
                        if (!cmd.StartsWith(" "))
                        {
                            cmd = " " + cmd;
                        }
                        PostMessageTools.SendCharString(cmd);
                        sendingLastEnter = true;
                    }
                }
            }
            catch (Exception ex) { Debug.LogException(ex); }
        }

        public void FilterCore_CommandLineText(object sender, ChatParserInterceptEventArgs e)
        {
            if (!e.Eat && TryLog(e.Text)) e.Eat = true;
        }

        internal static bool TryLog(string text)
        {
            const string local = "/tf log ";
            const string global = "/tfglobal log ";
            string prefix = text.StartsWith(global) ? global : local;
            if (!text.StartsWith(prefix)) return false;
            log.WriteInfo(text.Substring(prefix.Length));
            return true;
        }
    }
}
