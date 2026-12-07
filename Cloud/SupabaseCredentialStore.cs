using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace PatientAppointmentManager.Cloud
{
    // Stores only the optional remembered Supabase password, protected for this Windows user.
    public sealed class SupabaseCredentialStore
    {
        private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("SoHenBN.Supabase.Credential.v1");
        private readonly string _path;

        public SupabaseCredentialStore()
        {
            string folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PatientAppointmentManager");
            Directory.CreateDirectory(folder);
            _path = Path.Combine(folder, "supabase-credential.bin");
        }

        public void Save(string email, string password)
        {
            byte[] plain = Encoding.UTF8.GetBytes((email ?? "") + "\n" + (password ?? ""));
            byte[] encrypted = ProtectedData.Protect(plain, Entropy, DataProtectionScope.CurrentUser);
            try { File.WriteAllBytes(_path, encrypted); }
            finally { Array.Clear(plain, 0, plain.Length); Array.Clear(encrypted, 0, encrypted.Length); }
        }

        public string LoadPassword(string expectedEmail)
        {
            if (!File.Exists(_path)) return null;
            byte[] encrypted = null;
            byte[] plain = null;
            try
            {
                encrypted = File.ReadAllBytes(_path);
                plain = ProtectedData.Unprotect(encrypted, Entropy, DataProtectionScope.CurrentUser);
                string value = Encoding.UTF8.GetString(plain);
                int split = value.IndexOf('\n');
                if (split < 0 || !string.Equals(value.Substring(0, split), expectedEmail ?? "", StringComparison.OrdinalIgnoreCase))
                    return null;
                return value.Substring(split + 1);
            }
            catch
            {
                Clear();
                return null;
            }
            finally
            {
                if (plain != null) Array.Clear(plain, 0, plain.Length);
                if (encrypted != null) Array.Clear(encrypted, 0, encrypted.Length);
            }
        }

        public void Clear()
        {
            if (File.Exists(_path)) File.Delete(_path);
        }
    }
}