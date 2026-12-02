using System;
using System.Collections.Generic;
using System.Data;
using System.Data.SQLite;
using System.Globalization;
using System.IO;
using System.Web.Script.Serialization;

namespace PatientAppointmentManager.LanSync
{
    public sealed class SyncChangeApplyResult
    {
        public bool Applied { get; internal set; }
        public bool AlreadyApplied { get; internal set; }
        public bool BlockedByLocalPendingOperation { get; internal set; }
        public long Cursor { get; internal set; }
        public string Message { get; internal set; }
    }

    /// <summary>
    /// Applies one server change-feed entry to a workstation database.
    /// This class writes Appointments directly and deliberately never enqueues Outbox items.
    /// It is not wired to the application or Worker until initial database seeding and
    /// conflict-resolution UI are implemented and tested.
    /// </summary>
    public sealed class SyncChangeApplier
    {
        private readonly string _connectionString;
        private readonly JavaScriptSerializer _json = new JavaScriptSerializer();

        public SyncChangeApplier(string connectionString)
        {
            if (string.IsNullOrWhiteSpace(connectionString))
                throw new ArgumentException("Chuỗi kết nối SQLite không được để trống.", nameof(connectionString));
            _connectionString = connectionString;
            _json.MaxJsonLength = 512 * 1024;
            _json.RecursionLimit = 16;
            Initialize();
        }

        public SyncChangeApplyResult Apply(string serverKey, string changeJson)
        {
            if (string.IsNullOrWhiteSpace(serverKey) || serverKey.Length > 2048)
                throw new ArgumentException("ServerKey không hợp lệ.", nameof(serverKey));
            if (string.IsNullOrWhiteSpace(changeJson) || changeJson.Length > 512 * 1024)
                throw new InvalidDataException("Change feed entry rỗng hoặc vượt giới hạn.");

            Dictionary<string, object> envelope = ParseObject(changeJson, "Change feed entry");
            long sequence = RequiredInt64(envelope, "sequence", 1);
            string syncId = RequiredString(envelope, "syncId");
            Guid parsedId;
            if (!Guid.TryParseExact(syncId, "D", out parsedId))
                throw new InvalidDataException("syncId phải là GUID dạng D.");

            string changeType = RequiredString(envelope, "changeType");
            long rowVersion = RequiredInt64(envelope, "rowVersion", 1);
            string snapshotText = RequiredString(envelope, "snapshot");
            Dictionary<string, object> snapshot = ParseObject(snapshotText, "Snapshot");
            ValidateSnapshot(syncId, changeType, rowVersion, snapshot);

            using (var connection = new SQLiteConnection(_connectionString))
            {
                connection.Open();
                using (var transaction = connection.BeginTransaction(IsolationLevel.Serializable))
                {
                    EnsureBootstrapReady(connection, transaction, serverKey);
                    long cursor = ReadCursor(connection, transaction, serverKey);
                    if (sequence <= cursor)
                    {
                        transaction.Commit();
                        return new SyncChangeApplyResult {
                            AlreadyApplied = true, Cursor = cursor, Message = "Change đã được áp dụng."
                        };
                    }
                    if (sequence != cursor + 1)
                        throw new InvalidDataException("Change feed bị thiếu hoặc sai thứ tự; cursor chưa được cập nhật.");

                    if (HasUnsentLocalOperation(connection, transaction, syncId))
                    {
                        SaveIncomingConflict(connection, transaction, serverKey, sequence,
                            syncId, snapshotText, "Có thao tác cục bộ chưa đồng bộ cho lịch này.");
                        transaction.Commit();
                        return new SyncChangeApplyResult {
                            BlockedByLocalPendingOperation = true, Cursor = cursor,
                            Message = "Đang chờ xử lý thao tác cục bộ chưa đồng bộ."
                        };
                    }

                    if (string.Equals(changeType, "upsert", StringComparison.Ordinal))
                        ApplyUpsert(connection, transaction, syncId, rowVersion, snapshot);
                    else
                        ApplyDelete(connection, transaction, syncId, rowVersion, snapshot);

                    WriteCursor(connection, transaction, serverKey, sequence);
                    transaction.Commit();
                    return new SyncChangeApplyResult {
                        Applied = true, Cursor = sequence, Message = "Đã áp dụng thay đổi từ máy chủ."
                    };
                }
            }
        }

        private void Initialize()
        {
            using (var connection = new SQLiteConnection(_connectionString))
            using (var command = connection.CreateCommand())
            {
                connection.Open();
                command.CommandText = @"
CREATE TABLE IF NOT EXISTS SyncPullState(
    ServerKey TEXT PRIMARY KEY,
    Cursor INTEGER NOT NULL DEFAULT 0,
    UpdatedAtUtc TEXT NOT NULL
);
CREATE TABLE IF NOT EXISTS SyncIncomingConflicts(
    ServerKey TEXT NOT NULL,
    Sequence INTEGER NOT NULL,
    SyncId TEXT NOT NULL,
    SnapshotJson TEXT NOT NULL,
    DetectedAtUtc TEXT NOT NULL,
    Message TEXT NOT NULL,
    PRIMARY KEY(ServerKey, Sequence)
);
CREATE TABLE IF NOT EXISTS SyncBootstrapState(
    ServerKey TEXT PRIMARY KEY,
    State TEXT NOT NULL,
    SnapshotId TEXT NOT NULL,
    Watermark INTEGER NOT NULL,
    Sha256 TEXT NOT NULL,
    AppointmentCount INTEGER NOT NULL,
    TombstoneCount INTEGER NOT NULL,
    ActivatedAtUtc TEXT NOT NULL
);";
                command.ExecuteNonQuery();
            }
        }

        private static Dictionary<string, object> ParseObject(string json, string label)
        {
            try
            {
                var serializer = new JavaScriptSerializer { MaxJsonLength = 512 * 1024, RecursionLimit = 16 };
                var value = serializer.DeserializeObject(json) as Dictionary<string, object>;
                if (value == null) throw new InvalidDataException(label + " phải là JSON object.");
                return value;
            }
            catch (InvalidDataException) { throw; }
            catch (Exception) { throw new InvalidDataException(label + " không phải JSON hợp lệ."); }
        }

        private static void ValidateSnapshot(string syncId, string changeType, long rowVersion,
            IDictionary<string, object> snapshot)
        {
            if (string.Equals(changeType, "upsert", StringComparison.Ordinal))
            {
                if (!string.Equals(RequiredString(snapshot, "SyncId"), syncId, StringComparison.Ordinal))
                    throw new InvalidDataException("Snapshot SyncId không khớp change feed.");
                if (RequiredInt64(snapshot, "RowVersion", 1) != rowVersion)
                    throw new InvalidDataException("Snapshot RowVersion không khớp change feed.");
                RequiredString(snapshot, "PatientCode");
                RequiredString(snapshot, "PatientName");
                RequiredString(snapshot, "Department");
                RequiredString(snapshot, "ExamCode");
                RequiredString(snapshot, "ServiceName");
                RequiredString(snapshot, "InjectionStatus");
                RequiredString(snapshot, "AppointmentDate");
                RequiredString(snapshot, "Shift");
                RequiredString(snapshot, "Status");
                RequiredString(snapshot, "CreatedAt");
                return;
            }

            if (string.Equals(changeType, "delete", StringComparison.Ordinal))
            {
                if (!string.Equals(RequiredString(snapshot, "syncId"), syncId, StringComparison.Ordinal))
                    throw new InvalidDataException("Tombstone SyncId không khớp change feed.");
                if (RequiredInt64(snapshot, "rowVersion", 1) != rowVersion)
                    throw new InvalidDataException("Tombstone RowVersion không khớp change feed.");
                if (!RequiredBoolean(snapshot, "deleted"))
                    throw new InvalidDataException("Delete snapshot phải có deleted=true.");
                RequiredString(snapshot, "deletedAtUtc");
                return;
            }

            throw new InvalidDataException("changeType chỉ chấp nhận upsert hoặc delete.");
        }

        private static void ApplyUpsert(SQLiteConnection c, SQLiteTransaction tx, string syncId,
            long rowVersion, IDictionary<string, object> snapshot)
        {
            if (HasTombstone(c, tx, syncId))
                return; // A deleted SyncId is terminal and must never be resurrected.

            long localVersion;
            bool exists = TryGetLocalVersion(c, tx, syncId, out localVersion);
            if (exists && localVersion >= rowVersion)
                return; // Ignore duplicate or stale server state.

            using (var command = c.CreateCommand())
            {
                command.Transaction = tx;
                command.CommandText = exists
                    ? @"UPDATE Appointments SET PatientCode=@patientCode,PatientName=@patientName,
Department=@department,ExamCode=@examCode,ServiceName=@serviceName,InjectionStatus=@injectionStatus,
AppointmentDate=@appointmentDate,Shift=@shift,Status=@status,CreatedAt=@createdAt,
ReturnedAt=@returnedAt,RowVersion=@rowVersion WHERE SyncId=@syncId AND RowVersion<@rowVersion"
                    : @"INSERT INTO Appointments
(PatientCode,PatientName,Department,ExamCode,ServiceName,InjectionStatus,AppointmentDate,Shift,
Status,CreatedAt,ReturnedAt,SyncId,RowVersion)
VALUES(@patientCode,@patientName,@department,@examCode,@serviceName,@injectionStatus,@appointmentDate,
@shift,@status,@createdAt,@returnedAt,@syncId,@rowVersion)";
                Add(command, "@patientCode", snapshot, "PatientCode");
                Add(command, "@patientName", snapshot, "PatientName");
                Add(command, "@department", snapshot, "Department");
                Add(command, "@examCode", snapshot, "ExamCode");
                Add(command, "@serviceName", snapshot, "ServiceName");
                Add(command, "@injectionStatus", snapshot, "InjectionStatus");
                Add(command, "@appointmentDate", snapshot, "AppointmentDate");
                Add(command, "@shift", snapshot, "Shift");
                Add(command, "@status", snapshot, "Status");
                Add(command, "@createdAt", snapshot, "CreatedAt");
                Add(command, "@returnedAt", snapshot, "ReturnedAt");
                command.Parameters.AddWithValue("@syncId", syncId);
                command.Parameters.AddWithValue("@rowVersion", rowVersion);
                int affected = command.ExecuteNonQuery();
                if (affected != 1 && exists)
                    throw new InvalidOperationException("Lịch đã thay đổi trong khi áp dụng change feed.");
            }
        }

        private static void ApplyDelete(SQLiteConnection c, SQLiteTransaction tx, string syncId,
            long rowVersion, IDictionary<string, object> snapshot)
        {
            long localVersion;
            bool exists = TryGetLocalVersion(c, tx, syncId, out localVersion);
            if (exists && localVersion > rowVersion)
                return; // Do not apply a stale tombstone over a newer local version.

            long localId = 0;
            if (exists)
            {
                using (var find = c.CreateCommand())
                {
                    find.Transaction = tx;
                    find.CommandText = "SELECT Id FROM Appointments WHERE SyncId=@syncId";
                    find.Parameters.AddWithValue("@syncId", syncId);
                    localId = Convert.ToInt64(find.ExecuteScalar());
                }
                using (var audit = c.CreateCommand())
                {
                    audit.Transaction = tx;
                    audit.CommandText = "DELETE FROM AuditLog WHERE AppointmentId=@id";
                    audit.Parameters.AddWithValue("@id", localId);
                    audit.ExecuteNonQuery();
                }
                using (var delete = c.CreateCommand())
                {
                    delete.Transaction = tx;
                    delete.CommandText = "DELETE FROM Appointments WHERE SyncId=@syncId AND RowVersion<=@version";
                    delete.Parameters.AddWithValue("@syncId", syncId);
                    delete.Parameters.AddWithValue("@version", rowVersion);
                    delete.ExecuteNonQuery();
                }
            }

            using (var tombstone = c.CreateCommand())
            {
                tombstone.Transaction = tx;
                tombstone.CommandText = @"
INSERT INTO SyncTombstones(SyncId,DeletedAtUtc,RowVersion,DeletedByClientId)
VALUES(@syncId,@deletedAt,@version,'server')
ON CONFLICT(SyncId) DO UPDATE SET
DeletedAtUtc=excluded.DeletedAtUtc,RowVersion=excluded.RowVersion,DeletedByClientId='server'
WHERE excluded.RowVersion>SyncTombstones.RowVersion";
                tombstone.Parameters.AddWithValue("@syncId", syncId);
                tombstone.Parameters.AddWithValue("@deletedAt", RequiredString(snapshot, "deletedAtUtc"));
                tombstone.Parameters.AddWithValue("@version", rowVersion);
                tombstone.ExecuteNonQuery();
            }
        }

        private static bool HasUnsentLocalOperation(SQLiteConnection c, SQLiteTransaction tx, string syncId)
        {
            using (var command = c.CreateCommand())
            {
                command.Transaction = tx;
                command.CommandText = "SELECT 1 FROM Outbox WHERE AppointmentId=@syncId AND State<>@synced LIMIT 1";
                command.Parameters.AddWithValue("@syncId", syncId);
                command.Parameters.AddWithValue("@synced", (int)OfflineOperationState.Synced);
                return command.ExecuteScalar() != null;
            }
        }

        private static void SaveIncomingConflict(SQLiteConnection c, SQLiteTransaction tx,
            string serverKey, long sequence, string syncId, string snapshot, string message)
        {
            using (var command = c.CreateCommand())
            {
                command.Transaction = tx;
                command.CommandText = @"
INSERT OR IGNORE INTO SyncIncomingConflicts
(ServerKey,Sequence,SyncId,SnapshotJson,DetectedAtUtc,Message)
VALUES(@server,@sequence,@syncId,@snapshot,@at,@message)";
                command.Parameters.AddWithValue("@server", serverKey);
                command.Parameters.AddWithValue("@sequence", sequence);
                command.Parameters.AddWithValue("@syncId", syncId);
                command.Parameters.AddWithValue("@snapshot", snapshot);
                command.Parameters.AddWithValue("@at", DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture));
                command.Parameters.AddWithValue("@message", message);
                command.ExecuteNonQuery();
            }
        }

        private static void EnsureBootstrapReady(SQLiteConnection c, SQLiteTransaction tx, string serverKey)
        {
            using (var command = c.CreateCommand())
            {
                command.Transaction = tx;
                command.CommandText = "SELECT State FROM SyncBootstrapState WHERE ServerKey=@server";
                command.Parameters.AddWithValue("@server", serverKey);
                object value = command.ExecuteScalar();
                if (value == null || value == DBNull.Value
                    || !string.Equals(Convert.ToString(value, CultureInfo.InvariantCulture), "Ready",
                        StringComparison.Ordinal))
                    throw new InvalidOperationException(
                        "Máy trạm chưa hoàn tất bootstrap cho máy chủ này; không được áp dụng change feed.");
            }
        }

        private static long ReadCursor(SQLiteConnection c, SQLiteTransaction tx, string serverKey)
        {
            using (var command = c.CreateCommand())
            {
                command.Transaction = tx;
                command.CommandText = "SELECT Cursor FROM SyncPullState WHERE ServerKey=@server";
                command.Parameters.AddWithValue("@server", serverKey);
                object value = command.ExecuteScalar();
                return value == null || value == DBNull.Value ? 0 : Convert.ToInt64(value);
            }
        }

        private static void WriteCursor(SQLiteConnection c, SQLiteTransaction tx, string serverKey, long cursor)
        {
            using (var command = c.CreateCommand())
            {
                command.Transaction = tx;
                command.CommandText = @"
INSERT INTO SyncPullState(ServerKey,Cursor,UpdatedAtUtc)
VALUES(@server,@cursor,@at)
ON CONFLICT(ServerKey) DO UPDATE SET Cursor=excluded.Cursor,UpdatedAtUtc=excluded.UpdatedAtUtc
WHERE excluded.Cursor>SyncPullState.Cursor";
                command.Parameters.AddWithValue("@server", serverKey);
                command.Parameters.AddWithValue("@cursor", cursor);
                command.Parameters.AddWithValue("@at", DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture));
                command.ExecuteNonQuery();
            }
        }

        private static bool HasTombstone(SQLiteConnection c, SQLiteTransaction tx, string syncId)
        {
            using (var command = c.CreateCommand())
            {
                command.Transaction = tx;
                command.CommandText = "SELECT 1 FROM SyncTombstones WHERE SyncId=@syncId";
                command.Parameters.AddWithValue("@syncId", syncId);
                return command.ExecuteScalar() != null;
            }
        }

        private static bool TryGetLocalVersion(SQLiteConnection c, SQLiteTransaction tx,
            string syncId, out long version)
        {
            using (var command = c.CreateCommand())
            {
                command.Transaction = tx;
                command.CommandText = "SELECT RowVersion FROM Appointments WHERE SyncId=@syncId";
                command.Parameters.AddWithValue("@syncId", syncId);
                object value = command.ExecuteScalar();
                if (value == null || value == DBNull.Value) { version = 0; return false; }
                version = Convert.ToInt64(value);
                return true;
            }
        }

        private static void Add(SQLiteCommand command, string parameter,
            IDictionary<string, object> values, string key)
        {
            object value;
            if (!values.TryGetValue(key, out value) || value == null || value == DBNull.Value)
                command.Parameters.AddWithValue(parameter, DBNull.Value);
            else
                command.Parameters.AddWithValue(parameter, value);
        }

        private static string RequiredString(IDictionary<string, object> values, string key)
        {
            object value;
            if (!values.TryGetValue(key, out value) || value == null || value == DBNull.Value)
                throw new InvalidDataException("Thiếu trường " + key + ".");
            string text = Convert.ToString(value, CultureInfo.InvariantCulture);
            if (string.IsNullOrWhiteSpace(text))
                throw new InvalidDataException("Trường " + key + " rỗng.");
            return text;
        }

        private static long RequiredInt64(IDictionary<string, object> values, string key, long minimum)
        {
            object value;
            long result;
            if (!values.TryGetValue(key, out value) || value == null ||
                !long.TryParse(Convert.ToString(value, CultureInfo.InvariantCulture),
                    NumberStyles.Integer, CultureInfo.InvariantCulture, out result) || result < minimum)
                throw new InvalidDataException("Trường " + key + " không hợp lệ.");
            return result;
        }

        private static bool RequiredBoolean(IDictionary<string, object> values, string key)
        {
            object value;
            if (!values.TryGetValue(key, out value) || !(value is bool))
                throw new InvalidDataException("Trường " + key + " không hợp lệ.");
            return (bool)value;
        }
    }
}