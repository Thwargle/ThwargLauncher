using System;
using System.Collections.Generic;

namespace ThwargFilter.Channels
{
    class CommandSet
    {
        public readonly IList<Command> Commands;
        public readonly DateTime Acknowledgement;
        public DateTime WrittenUtc;
        public bool SupportsExtendedCommands;
        public bool Expired;
        public CommandSet(IList<Command> commands, DateTime acknowledgement)
        {
            this.Commands = commands;
            this.Acknowledgement = acknowledgement;
        }
    }
}
