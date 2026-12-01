using System;
using System.Data.SQLite;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace PatientAppointmentManager.LanSync
{
    /// <summary>
    /// One-time pairing codes for trusted, local server administration.
    /// Codes expire after five minutes and are stored only as SHA-256 hashes.
    /// Call only from a future local server-admin UI, never expose code creation publicly.
    /// </summary>
    public sealed class SyncPairingService
    {
        private readonly string _connectionString;
        private readonly SyncClientRegistry _registry;

        public SyncPairingService(string databasePath = null)
        {
            string path = databasePath;
            if (string.IsNullOrWhiteSpace(path))
            {
                string folder = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "PatientAppointmentManager");
                path = Path.Combine(folder, "appointments.db");
            }

            _connectionString = "Data Source=" + path + ";Version=3;";
            _registry = new SyncClientRegistry(path);
            Initialize();
        }

        /// <summary>Creates a one-time 8-digit code valid for five minutes.</summary>
        public string CreatePairingCode()
        {
            string code = GenerateCode();
            using (var connection = new SQLiteConnection(_connectionString))
            {
                connection.Open();
                using (var command = connection.CreateCommand())
                {
                    command.CommandText = @"
INSERT INTO SyncPairingCodes(PairingId, CodeHash, ExpiresAtUtc, CreatedAtUtc)
VALUES(@id, @hash, @expires, @created)";
                    command.Parameters.AddWithValue("@id", Guid.NewGuid().ToString("D"));
                    command.Parameters.AddWithValue("@hash", Hash(code));
                    command.Parameters.AddWithValue("@created", DateTime.UtcNow.ToString("o"));
                    command.Parameters.AddWithValue("@expires", DateTime.UtcNow.AddMinutes(5).ToString("o"));
                    command.ExecuteNonQuery();
                }
            }
            return code;
        }

        /// <summary>
        /// Consumes a valid code once and registers a new equal-permission client.
        /// Returns the bearer token exactly once; the caller must deliver it over HTTPS
        /// and save it on the client with SyncClientCredentialStore.
        /// </summary>
        public string Pair(string pairingCode, string displayName, out string clientId)
        {
            if (string.IsNullOrWhiteSpace(pairingCode) || pairingCode.Length != 8)
                throw new ArgumentException("Mã ghép đôi phải gồm 8 chữ số.", nameof(pairingCode));
            for (int i = 0; i < pairingCode.Length; i++)
                if (pairingCode[i] < '0' || pairingCode[i] > '9')
                    throw new ArgumentException("Mã ghép đôi không hợp lệ.", nameof(pairingCode));
            if (string.IsNullOrWhiteSpace(displayName))
                throw new ArgumentException("Tên máy không được để trống.", nameof(displayName));

            string token = SyncClientRegistry.GenerateBearerToken();
            string newClientId = Guid.NewGuid().ToString("D");
            string now = DateTime.UtcNow.ToString("o");
            string pairingId = null;

            using (var connection = new SQLiteConnection(_connectionString))
            {
                connection.Open();
                using (var transaction = connection.BeginTransaction())
                {
                    using (var find = connection.CreateCommand())
                    {
                        find.Transaction = transaction;
                        find.CommandText = @"
SELECT PairingId FROM SyncPairingCodes
WHERE CodeHash=@hash AND UsedAtUtc IS NULL AND ExpiresAtUtc>@now
ORDER BY CreatedAtUtc DESC LIMIT 1";
                        find.Parameters.AddWithValue("@hash", Hash(pairingCode));
                        find.Parameters.AddWithValue("@now", now);
                        object value = find.ExecuteScalar();
                        if (value == null || value == DBNull.Value)
                            throw new InvalidOperationException("Mã ghép đôi không đúng, đã sử dụng hoặc hết hạn.");
                        pairingId = Convert.ToString(value);
                    }

                    using (var consume = connection.CreateCommand())
                    {
                        consume.Transaction = transaction;
                        consume.CommandText = @"
UPDATE SyncPairingCodes SET UsedAtUtc=@now
WHERE PairingId=@id AND UsedAtUtc IS NULL AND ExpiresAtUtc>@now";
                        consume.Parameters.AddWithValue("@now", now);
                        consume.Parameters.AddWithValue("@id", pairingId);
                        if (consume.ExecuteNonQuery() != 1)
                            throw new InvalidOperationException("Mã ghép đôi đã được sử dụng hoặc hết hạn.");
                    }

                    using (var register = connection.CreateCommand())
                    {
                        register.Transaction = transaction;
                        register.CommandText = @"
INSERT INTO SyncClients(ClientId, DisplayName, TokenHash, IsRevoked, CreatedAtUtc)
VALUES(@clientId, @name, @tokenHash, 0, @created)";
                        register.Parameters.AddWithValue("@clientId", newClientId);
                        register.Parameters.AddWithValue("@name", displayName.Trim());
                        register.Parameters.AddWithValue("@tokenHash", Hash(token));
                        register.Parameters.AddWithValue("@created", now);
                        register.ExecuteNonQuery();
                    }
                    transaction.Commit();
                }
            }

            clientId = newClientId;
            return token;
        }

        private void Initialize()
        {
            using (var connection = new SQLiteConnection(_connectionString))
            {
                connection.Open();
                using (var command = connection.CreateCommand())
                {
                    command.CommandText = @"
CREATE TABLE IF NOT EXISTS SyncPairingCodes(
 PairingId TEXT PRIMARY KEY,
 CodeHash TEXT NOT NULL,
 CreatedAtUtc TEXT NOT NULL,
 ExpiresAtUtc TEXT NOT NULL,
 UsedAtUtc TEXT NULL
);
CREATE INDEX IF NOT EXISTS IX_SyncPairingCodes_CodeHash
ON SyncPairingCodes(CodeHash, ExpiresAtUtc, UsedAtUtc);";
                    command.ExecuteNonQuery();
                }
            }
        }

        private static string GenerateCode()
        {
            byte[] bytes = new byte[4];
            using (var random = RandomNumberGenerator.Create())
                random.GetBytes(bytes);
            uint value = BitConverter.ToUInt32(bytes, 0) % 100000000U;
            return value.ToString("D8");
        }

        private static string Hash(string value)
        {
            using (var sha = SHA256.Create())
            {
                byte[] bytes = sha.ComputeHash(Encoding.UTF8.GetBytes(value));
                var result = new StringBuilder(bytes.Length * 2);
                foreach (byte item in bytes) result.Append(item.ToString("x2"));
                return result.ToString();
            }
        }
    }
}
