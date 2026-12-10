using System;
using System.Security.Cryptography;
using System.Text;
using DataverseMcpMultiplexer.Settings;

namespace DataverseMcpMultiplexer.Plugin
{
    public sealed class DpapiSecretProtector : ISecretProtector
    {
        private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("DataverseMcpMultiplexer.v1");

        public string Protect(string plain)
        {
            if (string.IsNullOrEmpty(plain)) return plain;
            var data = ProtectedData.Protect(Encoding.UTF8.GetBytes(plain), Entropy, DataProtectionScope.CurrentUser);
            return Convert.ToBase64String(data);
        }

        public string Unprotect(string protectedValue)
        {
            if (string.IsNullOrEmpty(protectedValue)) return protectedValue;
            var data = ProtectedData.Unprotect(Convert.FromBase64String(protectedValue), Entropy, DataProtectionScope.CurrentUser);
            return Encoding.UTF8.GetString(data);
        }
    }
}
