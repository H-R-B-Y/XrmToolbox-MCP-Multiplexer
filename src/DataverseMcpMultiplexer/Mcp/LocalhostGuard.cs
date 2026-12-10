using System;
using System.Security.Cryptography;
using System.Text;

namespace DataverseMcpMultiplexer.Mcp
{
    public static class LocalhostGuard
    {
        /// <summary>Host header value such as "127.0.0.1:7890" or "localhost".</summary>
        public static bool IsLocalHostHeader(string host)
        {
            if (string.IsNullOrEmpty(host)) return false;
            return IsLocalHostName(StripPort(host));
        }

        /// <summary>Origin header such as "http://localhost:3000". Absent origin is allowed (non-browser clients).</summary>
        public static bool IsOriginAllowed(string origin)
        {
            if (string.IsNullOrEmpty(origin)) return true;
            Uri u;
            if (!Uri.TryCreate(origin, UriKind.Absolute, out u)) return false;
            if (u.Scheme != "http" && u.Scheme != "https") return false;
            return IsLocalHostName(u.Host.Trim('[', ']'));
        }

        private static string StripPort(string host)
        {
            host = host.Trim();
            if (host.StartsWith("["))
            {
                var end = host.IndexOf(']');
                return end > 0 ? host.Substring(1, end - 1) : host;
            }
            var colon = host.LastIndexOf(':');
            return colon >= 0 ? host.Substring(0, colon) : host;
        }

        private static bool IsLocalHostName(string h)
        {
            return string.Equals(h, "127.0.0.1", StringComparison.Ordinal)
                || string.Equals(h, "localhost", StringComparison.OrdinalIgnoreCase)
                || string.Equals(h, "::1", StringComparison.Ordinal);
        }

        public static bool TokenMatches(string authorizationHeader, string expectedToken)
        {
            if (string.IsNullOrEmpty(authorizationHeader) || string.IsNullOrEmpty(expectedToken)) return false;
            const string prefix = "Bearer ";
            if (!authorizationHeader.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return false;
            var supplied = authorizationHeader.Substring(prefix.Length).Trim();
            return FixedTimeEquals(Encoding.UTF8.GetBytes(supplied), Encoding.UTF8.GetBytes(expectedToken));
        }

        private static bool FixedTimeEquals(byte[] a, byte[] b)
        {
            var diff = a.Length ^ b.Length;
            var n = Math.Min(a.Length, b.Length);
            for (var i = 0; i < n; i++) diff |= a[i] ^ b[i];
            return diff == 0;
        }

        public static string NewToken()
        {
            var bytes = new byte[32];
            using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(bytes);
            return Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        }
    }
}
