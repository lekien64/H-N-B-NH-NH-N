using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace PatientAppointmentManager.LanSync
{
    /// <summary>
    /// Stores the paired client's ClientId and bearer token encrypted for the current
    /// Windows user. The token is never written as plaintext to disk.
    /// </summary>
    public sealed class SyncClientCredentialStore
    {
        private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("SoHenCT.LAN.ClientCredential.v1");

        private readonly string _filePath;

        public SyncClientCredentialStore(string filePath = null)
        {
            if (string.IsNullOrWhiteSpace(filePath))
            {
                string folder = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "PatientAppointmentManager");
                Directory.CreateDirectory(folder);
                filePath = Path.Combine(folder, "lan-client-credentials.dat");
            }
            _filePath = filePath;
        }

        public void Save(string clientId, string bearerToken)
        {
            if (string.IsNullOrWhiteSpace(clientId))
                throw new ArgumentException("ClientId không được để trống.", nameof(clientId));
            if (string.IsNullOrWhiteSpace(bearerToken) || bearerToken.Length < 32)
                throw new ArgumentException("Token không hợp lệ.", nameof(bearerToken));

            string plainText = clientId.Trim() + "\n" + bearerToken;
            byte[] encrypted = ProtectedData.Protect(
                Encoding.UTF8.GetBytes(plainText), Entropy, DataProtectionScope.CurrentUser);

            string directory = Path.GetDirectoryName(_filePath);
            if (!string.IsNullOrWhiteSpace(directory))
                Directory.CreateDirectory(directory);

            string temporaryPath = _filePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllBytes(temporaryPath, encrypted);
                if (File.Exists(_filePath))
                    File.Replace(temporaryPath, _filePath, null);
                else
                    File.Move(temporaryPath, _filePath);
            }
            finally
            {
                if (File.Exists(temporaryPath))
                    File.Delete(temporaryPath);
            }
        }

        public bool TryLoad(out string clientId, out string bearerToken)
        {
            clientId = null;
            bearerToken = null;
            if (!File.Exists(_filePath)) return false;

            byte[] encrypted = File.ReadAllBytes(_filePath);
            byte[] plain = ProtectedData.Unprotect(
                encrypted, Entropy, DataProtectionScope.CurrentUser);
            string[] parts = Encoding.UTF8.GetString(plain).Split(new[] { '\n' }, 2);
            if (parts.Length != 2 || string.IsNullOrWhiteSpace(parts[0]) || parts[1].Length < 32)
                throw new InvalidDataException("Thông tin ghép đôi trên máy không hợp lệ.");

            clientId = parts[0].Trim();
            bearerToken = parts[1].Trim();
            return true;
        }

        public void Clear()
        {
            if (File.Exists(_filePath))
                File.Delete(_filePath);
        }
    }
}
