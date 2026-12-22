using System;

namespace ThwargLauncher
{
    internal static class ClientArguments
    {
        // The retail tokenizer toggles quoting at each double quote, with no escape
        // for a literal quote. Backslashes are ordinary data, even before the close.
        internal static bool CanRepresent(string value)
        {
            return value != null && value.IndexOfAny(new[] { '"', '\0', '\r', '\n' }) < 0;
        }

        internal static string Quote(string value)
        {
            if (!CanRepresent(value))
                throw new ArgumentException("Client arguments cannot contain double quotes or line breaks.");
            if (value.Length > 0 && value.IndexOfAny(new[] { ' ', '\t' }) < 0) return value;
            // Leave trailing slashes outside the quotes for Windows argv readers too.
            int end = value.TrimEnd('\\').Length;
            return "\"" + value.Substring(0, end) + "\"" + value.Substring(end);
        }

        internal static string Build(ServerModel.ServerEmuEnum emu, string address, string name,
            string password, ServerModel.RodatEnum rodat)
        {
            var endpoint = ThwargUtils.AddressParser.Parse(address);
            if (string.IsNullOrWhiteSpace(endpoint.Ip) || endpoint.Port < 1 || endpoint.Port > 65535)
                throw new ArgumentException("Invalid server address or port.");
            string options = " -rodat " + (rodat == ServerModel.RodatEnum.On ? "on" : "off");
            if (emu == ServerModel.ServerEmuEnum.GDLE)
                return "-h " + Quote(endpoint.Ip) + " -p " + endpoint.Port + " -a " + Quote(name + ":" + password) + options;
            if (emu == ServerModel.ServerEmuEnum.ACE)
                return "-a " + Quote(name) + " -v " + Quote(password ?? "") + " -h " + Quote(address) + options;
            throw new ArgumentException("Unsupported server type.");
        }
    }
}
