using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Web.Script.Serialization;

namespace PatientAppointmentManager.Cloud
{
    // Tokens are encrypted for the current Windows user. Passwords are never stored.
    public sealed class CloudSessionStore
    {
        private static readonly byte[] Entropy =
            Encoding.UTF8.GetBytes("SoHenBN.Supabase.Session.v1");

        private readonly string _path;

        public CloudSessionStore()
        {
            string folder = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "PatientAppointmentManager");
            Directory.CreateDirectory(folder);
            _path = Path.Combine(folder, "cloud-session.bin");
        }

        public void Save(SupabaseSession session)
        {
            if (session == null) throw new ArgumentNullException(nameof(session));

            var serializer = new JavaScriptSerializer();
            byte[] plain = Encoding.UTF8.GetBytes(serializer.Serialize(session));
            byte[] encrypted = ProtectedData.Protect(
                plain, Entropy, DataProtectionScope.CurrentUser);
            string tempPath = _path + ".tmp";
            try
            {
                File.WriteAllBytes(tempPath, encrypted);
                if (File.Exists(_path)) File.Delete(_path);
                File.Move(tempPath, _path);
            }
            finally
            {
                if (File.Exists(tempPath)) File.Delete(tempPath);
                Array.Clear(plain, 0, plain.Length);
                Array.Clear(encrypted, 0, encrypted.Length);
            }
        }

        public SupabaseSession Load()
        {
            if (!File.Exists(_path)) return null;

            byte[] encrypted = null;
            byte[] plain = null;
            try
            {
                encrypted = File.ReadAllBytes(_path);
                plain = ProtectedData.Unprotect(
                    encrypted, Entropy, DataProtectionScope.CurrentUser);
                var serializer = new JavaScriptSerializer();
                return serializer.Deserialize<SupabaseSession>(
                    Encoding.UTF8.GetString(plain));
            }
            catch (CryptographicException)
            {
                // A session encrypted for another Windows account is unusable.
                Clear();
                return null;
            }
            catch
            {
                // A damaged or incompatible local session must never block app startup.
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
