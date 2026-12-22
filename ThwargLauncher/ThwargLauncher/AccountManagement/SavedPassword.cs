using System;
using System.Security.Cryptography;
using System.Text;

namespace ThwargLauncher
{
    internal static class SavedPassword
    {
        public static string Protect(string password)
        {
            return Convert.ToBase64String(ProtectedData.Protect(
                Encoding.UTF8.GetBytes(password), null, DataProtectionScope.CurrentUser));
        }

        public static string Unprotect(string value)
        {
            return Encoding.UTF8.GetString(ProtectedData.Unprotect(
                Convert.FromBase64String(value), null, DataProtectionScope.CurrentUser));
        }
    }
}
