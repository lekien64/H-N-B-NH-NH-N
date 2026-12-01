using System;
using System.Data;
using System.Data.SQLite;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace PatientAppointmentManager.LanSync
{
    /// <summary>
    /// Server-side registry for equal-permission LAN clients.
    /// Registration and revocation must be called only by trusted local server administration code.
    /// Raw bearer tokens are never stored in SQLite.
    /// </summary>
    public sealed class SyncClientRegistry
    {
        private readonly string _connectionString;

        public SyncClientRegistry(string databasePath = null)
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
        }

        /// <summary>
        /// Creates a cryptographically random bearer token. The caller must show it
        /// to the administrator once and deliver it to the client through a trusted channel.
        /// Never write the returned value to logs or configuration files in plaintext.
        /// </summary>
        public static string GenerateBearerToken()
        {
            byte[] bytes = new byte[32];
            using (var random = RandomNumberGenerator.Create())
                random.GetBytes(bytes);

            return Convert.ToBase64String(bytes)
                .TrimEnd('=')
                .Replace('+', '-')
                .Replace('/', '_');
        }

        /// <summary>
        /// Registers a new equal-permission client and returns its one-time bearer token.
        /// The raw token is stored nowhere by this registry; only its SHA-256 hash is persisted.
        /// </summary>
        public string RegisterNewClient(string displayName, out string clientId)
        {
            if (string.IsNullOrWhiteSpace(displayName))
                throw new ArgumentException("Tên máy không được để trống.", nameof(displayName));

            clientId = Guid.NewGuid().ToString("D");
            string token = GenerateBearerToken();
            Register(clientId, displayName, token);
            return token;
        }

        public void Register(string clientId, string displayName, string bearerToken)
        {
            if (string.IsNullOrWhiteSpace(clientId))
                throw new ArgumentException("ClientId không được để trống.", nameof(clientId));
            if (string.IsNullOrWhiteSpace(displayName))
                throw new ArgumentException("Tên máy không được để trống.", nameof(displayName));
            ValidateToken(bearerToken);

            using (var connection = new SQLiteConnection(_connectionString))
            {
                connection.Open();
                using (var command = connection.CreateCommand())
                {
                    command.CommandText = @"
INSERT INTO SyncClients(ClientId, DisplayName, TokenHash, IsRevoked, CreatedAtUtc)
VALUES(@clientId, @displayName, @tokenHash, 0, @createdAt)";
                    command.Parameters.AddWithValue("@clientId", clientId.Trim());
                    command.Parameters.AddWithValue("@displayName", displayName.Trim());
                    command.Parameters.AddWithValue("@tokenHash", HashToken(bearerToken));
                    command.Parameters.AddWithValue("@createdAt", DateTime.UtcNow.ToString("o"));
                    command.ExecuteNonQuery();
                }
            }
        }

        /// <summary>Returns the registered ClientId, or null when token is unknown/revoked.</summary>
        public string Authenticate(string bearerToken)
        {
            if (string.IsNullOrWhiteSpace(bearerToken)) return null;

            string clientId = null;
            using (var connection = new SQLiteConnection(_connectionString))
            {
                connection.Open();
                using (var transaction = connection.BeginTransaction())
                using (var command = connection.CreateCommand())
                {
                    command.Transaction = transaction;
                    command.CommandText = @"
SELECT ClientId FROM SyncClients
WHERE TokenHash=@tokenHash AND IsRevoked=0 LIMIT 1";
                    command.Parameters.AddWithValue("@tokenHash", HashToken(bearerToken));
                    object value = command.ExecuteScalar();
                    if (value != null && value != DBNull.Value)
                    {
                        clientId = Convert.ToString(value);
                        using (var update = connection.CreateCommand())
                        {
                            update.Transaction = transaction;
                            update.CommandText = "UPDATE SyncClients SET LastSeenAtUtc=@seen WHERE ClientId=@clientId AND IsRevoked=0";
                            update.Parameters.AddWithValue("@seen", DateTime.UtcNow.ToString("o"));
                            update.Parameters.AddWithValue("@clientId", clientId);
                            update.ExecuteNonQuery();
                        }
                    }
                    transaction.Commit();
                }
            }
            return clientId;
        }

        public bool Revoke(string clientId)
        {
            if (string.IsNullOrWhiteSpace(clientId))
                throw new ArgumentException("ClientId không được để trống.", nameof(clientId));

            using (var connection = new SQLiteConnection(_connectionString))
            using (var command = connection.CreateCommand())
            {
                connection.Open();
                command.CommandText = "UPDATE SyncClients SET IsRevoked=1 WHERE ClientId=@clientId AND IsRevoked=0";
                command.Parameters.AddWithValue("@clientId", clientId.Trim());
                return command.ExecuteNonQuery() == 1;
            }
        }

        private static void ValidateToken(string token)
        {
            if (string.IsNullOrWhiteSpace(token) || token.Length < 32)
                throw new ArgumentException("Token phải có ít nhất 32 ký tự ngẫu nhiên.", nameof(token));
        }

        private static string HashToken(string token)
        {
            using (var sha = SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(Encoding.UTF8.GetBytes(token));
                var result = new StringBuilder(hash.Length * 2);
                foreach (byte value in hash) result.Append(value.ToString("x2"));
                return result.ToString();
            }
        }
    }
}
