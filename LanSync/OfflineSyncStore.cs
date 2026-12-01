using System;
using System.Data;
using System.Data.SQLite;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace PatientAppointmentManager.LanSync
{
    /// <summary>Durable encrypted Outbox stored locally on each client machine.</summary>
    public sealed class OfflineSyncStore
    {
        private readonly string _connectionString;
        private readonly byte[] _entropy;

        public OfflineSyncStore(string clientId)
        {
            if (string.IsNullOrWhiteSpace(clientId)) throw new ArgumentException("ClientId không được để trống.", nameof(clientId));
            string folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "PatientAppointmentManager");
            Directory.CreateDirectory(folder);
            string path = Path.Combine(folder, "appointments.db");
            _connectionString = "Data Source=" + path + ";Version=3;";
            _entropy = Encoding.UTF8.GetBytes("SoHenCT.OfflineSync.v1|" + clientId);
            Initialize();
        }

        private void Initialize()
        {
            using (var c = new SQLiteConnection(_connectionString))
            {
                c.Open();
                using (var cmd = c.CreateCommand())
                {
                    cmd.CommandText = @"PRAGMA journal_mode=WAL;
PRAGMA synchronous=FULL;
CREATE TABLE IF NOT EXISTS Outbox(
 Sequence INTEGER PRIMARY KEY AUTOINCREMENT, OperationId TEXT NOT NULL UNIQUE,
 ClientId TEXT NOT NULL, AppointmentId TEXT NOT NULL, OperationType INTEGER NOT NULL,
 ProtectedPayload BLOB NOT NULL, ProtectedRequestBody BLOB NULL, ExpectedRowVersion INTEGER NULL, CreatedAtUtc TEXT NOT NULL,
 AttemptCount INTEGER NOT NULL DEFAULT 0, State INTEGER NOT NULL DEFAULT 0, LastError TEXT NOT NULL DEFAULT '');
CREATE INDEX IF NOT EXISTS IX_Outbox_StateSequence ON Outbox(State, Sequence);
CREATE TABLE IF NOT EXISTS SyncConflicts(
 OperationId TEXT PRIMARY KEY, AppointmentId TEXT NOT NULL, DetectedAtUtc TEXT NOT NULL,
 ServerSnapshotJson TEXT NULL, Message TEXT NOT NULL);";
                    cmd.ExecuteNonQuery();
                }
                // Upgrade databases created by earlier builds without exposing patient data.
                using (var check = c.CreateCommand())
                {
                    check.CommandText = "PRAGMA table_info(Outbox)";
                    bool exists = false;
                    using (var reader = check.ExecuteReader())
                        while (reader.Read())
                            if (string.Equals(Convert.ToString(reader["name"]), "ProtectedRequestBody", StringComparison.OrdinalIgnoreCase))
                                exists = true;
                    if (!exists)
                    {
                        using (var alter = c.CreateCommand())
                        {
                            alter.CommandText = "ALTER TABLE Outbox ADD COLUMN ProtectedRequestBody BLOB NULL";
                            alter.ExecuteNonQuery();
                        }
                    }
                }
            }
        }

        public string Enqueue(string clientId, string appointmentId, OfflineOperationType type, string payloadJson, long? expectedRowVersion)
        {
            if (string.IsNullOrWhiteSpace(payloadJson)) throw new ArgumentException("Payload không được để trống.", nameof(payloadJson));
            if (string.IsNullOrWhiteSpace(appointmentId)) throw new ArgumentException("AppointmentId không được để trống.", nameof(appointmentId));
            if (string.IsNullOrWhiteSpace(clientId)) throw new ArgumentException("ClientId không được để trống.", nameof(clientId));
            string id = Guid.NewGuid().ToString("D");
            using (var c = new SQLiteConnection(_connectionString))
            {
                c.Open();
                using (var tx = c.BeginTransaction())
                {
                    EnqueueInTransaction(c, tx, _entropy, id, clientId, appointmentId, type, payloadJson, expectedRowVersion);
                    tx.Commit();
                }
            }
            return id;
        }

        /// <summary>
        /// Adds an Outbox item inside the caller's appointments.db transaction.
        /// The appointment mutation and its sync intent therefore commit or roll back together.
        /// </summary>
        public static string EnqueueInTransaction(SQLiteConnection connection, SQLiteTransaction transaction,
            byte[] entropy, string operationId, string clientId, string appointmentId,
            OfflineOperationType type, string payloadJson, long? expectedRowVersion)
        {
            if (connection == null) throw new ArgumentNullException(nameof(connection));
            if (transaction == null) throw new ArgumentNullException(nameof(transaction));
            if (entropy == null) throw new ArgumentNullException(nameof(entropy));
            if (string.IsNullOrWhiteSpace(operationId)) operationId = Guid.NewGuid().ToString("D");
            if (string.IsNullOrWhiteSpace(payloadJson)) throw new ArgumentException("Payload không được để trống.", nameof(payloadJson));
            string createdAtUtc = DateTime.UtcNow.ToString("o");
            var serializer = new System.Web.Script.Serialization.JavaScriptSerializer();
            object wirePayload = serializer.DeserializeObject(payloadJson);
            string requestBody = serializer.Serialize(new {
                operationId = operationId, clientId = clientId, appointmentId = appointmentId,
                operationType = type.ToString(), expectedRowVersion = expectedRowVersion,
                createdAtUtc = createdAtUtc, payload = wirePayload
            });
            byte[] payload = ProtectedData.Protect(Encoding.UTF8.GetBytes(payloadJson), entropy, DataProtectionScope.CurrentUser);
            byte[] protectedBody = ProtectedData.Protect(Encoding.UTF8.GetBytes(requestBody), entropy, DataProtectionScope.CurrentUser);
            using (var cmd = connection.CreateCommand())
            {
                cmd.Transaction = transaction;
                cmd.CommandText = @"INSERT INTO Outbox(OperationId,ClientId,AppointmentId,OperationType,ProtectedPayload,ProtectedRequestBody,ExpectedRowVersion,CreatedAtUtc,State)
VALUES(@id,@client,@appointment,@type,@payload,@requestBody,@version,@created,@state)";
                cmd.Parameters.AddWithValue("@id", operationId);
                cmd.Parameters.AddWithValue("@client", clientId);
                cmd.Parameters.AddWithValue("@appointment", appointmentId);
                cmd.Parameters.AddWithValue("@type", (int)type);
                cmd.Parameters.Add("@payload", DbType.Binary).Value = payload;
                cmd.Parameters.Add("@requestBody", DbType.Binary).Value = protectedBody;
                cmd.Parameters.AddWithValue("@version", (object)expectedRowVersion ?? DBNull.Value);
                cmd.Parameters.AddWithValue("@created", createdAtUtc);
                cmd.Parameters.AddWithValue("@state", (int)OfflineOperationState.Pending);
                cmd.ExecuteNonQuery();
            }
            return operationId;
        }

        public OfflineSyncOperation TryClaimNext()
        {
            using (var c = new SQLiteConnection(_connectionString))
            {
                c.Open();
                using (var tx = c.BeginTransaction(IsolationLevel.Serializable))
                {
                    long sequence;
                    using (var find = c.CreateCommand())
                    {
                        find.Transaction = tx;
                        find.CommandText = "SELECT Sequence FROM Outbox WHERE State=@state ORDER BY Sequence LIMIT 1";
                        find.Parameters.AddWithValue("@state", (int)OfflineOperationState.Pending);
                        object value = find.ExecuteScalar();
                        if (value == null || value == DBNull.Value) { tx.Commit(); return null; }
                        sequence = Convert.ToInt64(value);
                    }
                    using (var update = c.CreateCommand())
                    {
                        update.Transaction = tx;
                        update.CommandText = "UPDATE Outbox SET State=@sending,AttemptCount=AttemptCount+1 WHERE Sequence=@seq AND State=@pending";
                        update.Parameters.AddWithValue("@sending", (int)OfflineOperationState.Sending);
                        update.Parameters.AddWithValue("@seq", sequence);
                        update.Parameters.AddWithValue("@pending", (int)OfflineOperationState.Pending);
                        if (update.ExecuteNonQuery() != 1) { tx.Rollback(); return null; }
                    }
                    OfflineSyncOperation item;
                    using (var read = c.CreateCommand())
                    {
                        read.Transaction = tx;
                        read.CommandText = "SELECT * FROM Outbox WHERE Sequence=@seq";
                        read.Parameters.AddWithValue("@seq", sequence);
                        using (var r = read.ExecuteReader())
                        {
                            if (!r.Read()) throw new InvalidOperationException("Không đọc được thao tác Outbox.");
                            byte[] protectedPayload = (byte[])r["ProtectedPayload"];
                            byte[] protectedRequestBody = r["ProtectedRequestBody"] == DBNull.Value
                                ? null : (byte[])r["ProtectedRequestBody"];
                            string createdAt = Convert.ToString(r["CreatedAtUtc"]);
                            string payloadJson = Encoding.UTF8.GetString(ProtectedData.Unprotect(protectedPayload, _entropy, DataProtectionScope.CurrentUser));
                            string operationId = Convert.ToString(r["OperationId"]);
                            string clientId = Convert.ToString(r["ClientId"]);
                            string appointmentId = Convert.ToString(r["AppointmentId"]);
                            var operationType = (OfflineOperationType)Convert.ToInt32(r["OperationType"]);
                            long? expectedVersion = r["ExpectedRowVersion"] == DBNull.Value ? (long?)null : Convert.ToInt64(r["ExpectedRowVersion"]);
                            int attemptCount = Convert.ToInt32(r["AttemptCount"]);
                            string lastError = Convert.ToString(r["LastError"]);
                            r.Close();
                            // One-time migration for old queued rows: persist their exact wire body before first send.
                            if (protectedRequestBody == null)
                            {
                                var serializer = new System.Web.Script.Serialization.JavaScriptSerializer();
                                object wirePayload = serializer.DeserializeObject(payloadJson);
                                string body = serializer.Serialize(new {
                                    operationId = operationId, clientId = clientId, appointmentId = appointmentId,
                                    operationType = operationType.ToString(), expectedRowVersion = expectedVersion,
                                    createdAtUtc = DateTime.Parse(createdAt).ToUniversalTime().ToString("o"),
                                    payload = wirePayload
                                });
                                protectedRequestBody = ProtectedData.Protect(Encoding.UTF8.GetBytes(body), _entropy, DataProtectionScope.CurrentUser);
                                using (var saveBody = c.CreateCommand())
                                {
                                    saveBody.Transaction = tx;
                                    saveBody.CommandText = "UPDATE Outbox SET ProtectedRequestBody=@body WHERE Sequence=@seq AND ProtectedRequestBody IS NULL";
                                    saveBody.Parameters.Add("@body", DbType.Binary).Value = protectedRequestBody;
                                    saveBody.Parameters.AddWithValue("@seq", sequence);
                                    saveBody.ExecuteNonQuery();
                                }
                            }
                            item = new OfflineSyncOperation {
                                OperationId = operationId, ClientId = clientId, AppointmentId = appointmentId,
                                OperationType = operationType, PayloadJson = payloadJson,
                                RequestBody = Encoding.UTF8.GetString(ProtectedData.Unprotect(protectedRequestBody, _entropy, DataProtectionScope.CurrentUser)),
                                ExpectedRowVersion = expectedVersion,
                                CreatedAtUtc = DateTime.Parse(createdAt).ToUniversalTime(),
                                AttemptCount = attemptCount, State = OfflineOperationState.Sending,
                                LastError = lastError
                            };
                        }
                    }
                    tx.Commit();
                    return item;
                }
            }
        }

        public void MarkSynced(string id) { SetState(id, OfflineOperationState.Synced, ""); }
        public void MarkRetry(string id, string error) { SetState(id, OfflineOperationState.Pending, error); }
        public void MarkFailed(string id, string error) { SetState(id, OfflineOperationState.Failed, error); }

        public void MarkConflict(string id, string appointmentId, string message, string snapshotJson)
        {
            using (var c = new SQLiteConnection(_connectionString))
            {
                c.Open();
                using (var tx = c.BeginTransaction())
                using (var cmd = c.CreateCommand())
                {
                    cmd.Transaction = tx;
                    cmd.CommandText = @"INSERT OR REPLACE INTO SyncConflicts(OperationId,AppointmentId,DetectedAtUtc,ServerSnapshotJson,Message)
VALUES(@id,@appointment,@at,@snapshot,@message)";
                    cmd.Parameters.AddWithValue("@id", id);
                    cmd.Parameters.AddWithValue("@appointment", appointmentId ?? "");
                    cmd.Parameters.AddWithValue("@at", DateTime.UtcNow.ToString("o"));
                    cmd.Parameters.AddWithValue("@snapshot", (object)snapshotJson ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("@message", Limit(message));
                    cmd.ExecuteNonQuery();
                    using (var update = c.CreateCommand())
                    {
                        update.Transaction = tx;
                        update.CommandText = "UPDATE Outbox SET State=@state,LastError=@error WHERE OperationId=@id";
                        update.Parameters.AddWithValue("@state", (int)OfflineOperationState.Conflict);
                        update.Parameters.AddWithValue("@error", Limit(message));
                        update.Parameters.AddWithValue("@id", id);
                        update.ExecuteNonQuery();
                    }
                    tx.Commit();
                }
            }
        }

        public OfflineSyncSummary GetSummary()
        {
            var s = new OfflineSyncSummary();
            using (var c = new SQLiteConnection(_connectionString))
            {
                c.Open();
                using (var cmd = c.CreateCommand())
                {
                    cmd.CommandText = "SELECT State,COUNT(*) FROM Outbox GROUP BY State";
                    using (var r = cmd.ExecuteReader())
                        while (r.Read())
                        {
                            int n = Convert.ToInt32(r[1]);
                            switch ((OfflineOperationState)Convert.ToInt32(r[0])) {
                                case OfflineOperationState.Pending: s.Pending=n; break;
                                case OfflineOperationState.Sending: s.Sending=n; break;
                                case OfflineOperationState.Synced: s.Synced=n; break;
                                case OfflineOperationState.Conflict: s.Conflicts=n; break;
                                case OfflineOperationState.Failed: s.Failed=n; break;
                            }
                        }
                }
            }
            return s;
        }

        public void RecoverInterruptedOperations()
        {
            using (var c = new SQLiteConnection(_connectionString))
            using (var cmd = c.CreateCommand())
            {
                c.Open();
                cmd.CommandText = "UPDATE Outbox SET State=@pending,LastError='Khôi phục sau khi ứng dụng đóng đột ngột' WHERE State=@sending";
                cmd.Parameters.AddWithValue("@pending", (int)OfflineOperationState.Pending);
                cmd.Parameters.AddWithValue("@sending", (int)OfflineOperationState.Sending);
                cmd.ExecuteNonQuery();
            }
        }

        private void SetState(string id, OfflineOperationState state, string error)
        {
            using (var c = new SQLiteConnection(_connectionString))
            using (var cmd = c.CreateCommand())
            {
                c.Open();
                cmd.CommandText = "UPDATE Outbox SET State=@state,LastError=@error WHERE OperationId=@id";
                cmd.Parameters.AddWithValue("@state", (int)state);
                cmd.Parameters.AddWithValue("@error", Limit(error));
                cmd.Parameters.AddWithValue("@id", id);
                if (cmd.ExecuteNonQuery() != 1) throw new InvalidOperationException("Không tìm thấy thao tác đồng bộ.");
            }
        }
        private static string MakeSafeFileName(string value)
        {
            var b = new StringBuilder();
            foreach (char ch in value) b.Append(Array.IndexOf(Path.GetInvalidFileNameChars(), ch) >= 0 ? '_' : ch);
            return b.ToString();
        }
        private static string Limit(string value) { value=value??""; return value.Length<=1000?value:value.Substring(0,1000); }
    }
}
