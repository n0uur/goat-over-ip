using System;

namespace GoatOverIP.Core.Net
{
    // What players type or paste to find each other.
    public static class JoinTarget
    {
        // "192.168.1.5", "192.168.1.5:7777", "host.name:7777", "[::1]:7777" or a bare IPv6 address.
        public static bool TryParseAddress(string text, int defaultPort, out string host, out int port)
        {
            host = null;
            port = defaultPort;
            text = (text ?? string.Empty).Trim();
            if (text.Length == 0) return false;

            string portText = null;
            if (text[0] == '[')
            {
                int end = text.IndexOf(']');
                if (end < 2) return false;
                host = text.Substring(1, end - 1);
                string rest = text.Substring(end + 1);
                if (rest.Length > 0 && rest[0] != ':') return false;
                if (rest.Length > 0) portText = rest.Substring(1);
            }
            else
            {
                int colon = text.IndexOf(':');
                // More than one colon without brackets is an IPv6 address on its own.
                if (colon >= 0 && colon == text.LastIndexOf(':'))
                {
                    host = text.Substring(0, colon);
                    portText = text.Substring(colon + 1);
                }
                else host = text;
            }

            if (host.Length == 0) return false;
            foreach (char c in host)
                if (char.IsWhiteSpace(c) || c == '/') return false;
            return portText == null || TryParsePort(portText, out port);
        }

        public static bool TryParsePort(string text, out int port) =>
            int.TryParse((text ?? string.Empty).Trim(), out port) && port > 0 && port <= ushort.MaxValue;

        // A Steam lobby id. Also tells whether something on the clipboard is worth offering.
        public static bool TryParseLobbyCode(string text, out string code)
        {
            code = (text ?? string.Empty).Trim();
            if (code.Length < 17 || code.Length > 20 || !ulong.TryParse(code, out _)) code = null;
            return code != null;
        }
    }
}
