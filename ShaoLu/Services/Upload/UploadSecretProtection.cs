using System;
using System.Security.Cryptography;
using System.Text;

namespace ShaoLu.Services.Upload
{
    /// <summary>
    /// 上传 API Key 的本机保护：用 Windows DPAPI（当前用户）加密后再写进 settings.json，
    /// 换用户或换机器无法解密；不提供明文回退，也不把 Key 写进任何日志。
    /// </summary>
    public static class UploadSecretProtection
    {
        private const string Prefix = "dpapi:";
        private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("AutoShaoLu.Upload.v1");

        /// <summary>加密 API Key；空串返回空串。</summary>
        public static string Protect(string plain)
        {
            if (string.IsNullOrEmpty(plain)) return string.Empty;

            byte[] protectedBytes = ProtectedData.Protect(
                Encoding.UTF8.GetBytes(plain), Entropy, DataProtectionScope.CurrentUser);
            return Prefix + Convert.ToBase64String(protectedBytes);
        }

        /// <summary>解密 API Key；没有密文、密文损坏或换了用户时返回 false。</summary>
        public static bool TryUnprotect(string stored, out string plain)
        {
            plain = string.Empty;
            if (string.IsNullOrEmpty(stored) || !stored.StartsWith(Prefix, StringComparison.Ordinal))
                return false;

            try
            {
                byte[] bytes = Convert.FromBase64String(stored.Substring(Prefix.Length));
                byte[] clear = ProtectedData.Unprotect(bytes, Entropy, DataProtectionScope.CurrentUser);
                plain = Encoding.UTF8.GetString(clear);
                return true;
            }
            catch
            {
                plain = string.Empty;
                return false;
            }
        }
    }
}

