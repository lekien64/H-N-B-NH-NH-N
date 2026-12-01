using System;
using System.Collections.Generic;
using System.Data;
using System.Data.SQLite;
using System.Globalization;
using System.Web.Script.Serialization;

namespace PatientAppointmentManager.LanSync
{
    /// <summary>
    /// Atomic server-side operation processor. This class is intentionally not wired to HTTP routes.
    /// Call only after authenticating the bearer token and validating the raw request.
    /// </summary>
    public sealed class SyncOperationProcessor
    {
        private readonly string _connectionString;
        private readonly JavaScriptSerializer _json = new JavaScriptSerializer();

        public SyncOperationProcessor(string connectionString)
        {
            if (string.IsNullOrWhiteSpace(connectionString))
                throw new ArgumentException("Chuỗi kết nối SQLite máy chủ không được để trống.", nameof(connectionString));
            _connectionString = connectionString;
            _json.MaxJsonLength = 256 * 1024;
            _json.RecursionLimit = 16;
        }

        public SyncOperationResult Apply(SyncOperationRequest request, string authenticatedClientId)
        {
            if (request == null) throw new ArgumentNullException(nameof(request));
            if (string.IsNullOrWhiteSpace(authenticatedClientId) ||
                !string.Equals(request.ClientId, authenticatedClientId, StringComparison.Ordinal))
                throw new UnauthorizedAccessException("ClientId không khớp danh tính đã xác thực.");

            using (var connection = new SQLiteConnection(_connectionString))
            {
                connection.Open();
                using (var transaction = connection.BeginTransaction(IsolationLevel.Serializable))
                {
                    string priorClient;
                    string priorHash;
                    string priorResponse;
                    if (TryGetOperation(connection, transaction, request.OperationId,
                        out priorClient, out priorHash, out priorResponse))
                    {
                        if (!string.Equals(priorClient, authenticatedClientId, StringComparison.Ordinal) ||
                            !string.Equals(priorHash, request.RequestHash, StringComparison.Ordinal))
                            throw new SyncOperationConflictException("OperationId đã được sử dụng cho request khác.");
                        transaction.Commit();
                        return new SyncOperationResult(CreateReplayResponse(priorResponse), true);
                    }

                    if (HasTombstone(connection, transaction, request.AppointmentId))
                        throw new SyncOperationConflictException("Lịch đã bị xóa trên máy chủ.");

                    long newVersion;
                    switch (request.OperationType)
                    {
                        case OfflineOperationType.CreateAppointment:
                            ApplyCreate(connection, transaction, request);
                            newVersion = 1;
                            break;
                        case OfflineOperationType.ChangeAppointment:
                            newVersion = ApplyChange(connection, transaction, request);
                            break;
                        case OfflineOperationType.ReturnAppointment:
                            newVersion = ApplyReturn(connection, transaction, request);
                            break;
                        case OfflineOperationType.DeleteAppointment:
                            newVersion = ApplyDelete(connection, transaction, request, authenticatedClientId);
                            break;
                        default:
                            throw new InvalidOperationException("Loại thao tác đồng bộ không được hỗ trợ.");
                    }

                    WriteChangeFeed(connection, transaction, request, newVersion);
                    string responseJson = _json.Serialize(new {
                        operationId = request.OperationId,
                        appointmentId = request.AppointmentId,
                        applied = true,
                        rowVersion = newVersion,
                        replayed = false
                    });
                    using (var insert = connection.CreateCommand())
                    {
                        insert.Transaction = transaction;
                        insert.CommandText = @"INSERT INTO SyncOperations
(OperationId,ClientId,AppointmentSyncId,OperationType,RequestHash,ResponseJson,AppliedAtUtc)
VALUES(@operationId,@clientId,@syncId,@type,@hash,@response,@appliedAt)";
                        insert.Parameters.AddWithValue("@operationId", request.OperationId);
                        insert.Parameters.AddWithValue("@clientId", authenticatedClientId);
                        insert.Parameters.AddWithValue("@syncId", request.AppointmentId);
                        insert.Parameters.AddWithValue("@type", (int)request.OperationType);
                        insert.Parameters.AddWithValue("@hash", request.RequestHash);
                        insert.Parameters.AddWithValue("@response", responseJson);
                        insert.Parameters.AddWithValue("@appliedAt", DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture));
                        insert.ExecuteNonQuery();
                    }
                    transaction.Commit();
                    return new SyncOperationResult(responseJson, false);
                }
            }
        }

        private void WriteChangeFeed(SQLiteConnection c, SQLiteTransaction tx,
            SyncOperationRequest request, long rowVersion)
        {
            var snapshot = new Dictionary<string, object>();
            string changeType;
            if (request.OperationType == OfflineOperationType.DeleteAppointment)
            {
                changeType = "delete";
                snapshot["syncId"] = request.AppointmentId;
                snapshot["deleted"] = true;
                snapshot["rowVersion"] = rowVersion;
                snapshot["deletedAtUtc"] = Value(request.Payload, "deletedAt");
            }
            else
            {
                changeType = "upsert";
                using (var cmd = c.CreateCommand())
                {
                    cmd.Transaction = tx;
                    cmd.CommandText = @"SELECT PatientCode,PatientName,Department,ExamCode,ServiceName,
InjectionStatus,AppointmentDate,Shift,Status,CreatedAt,ReturnedAt,SyncId,RowVersion
FROM Appointments WHERE SyncId=@syncId LIMIT 1";
                    cmd.Parameters.AddWithValue("@syncId", request.AppointmentId);
                    using (var reader = cmd.ExecuteReader())
                    {
                        if (!reader.Read())
                            throw new InvalidOperationException("Không tìm thấy lịch để tạo change feed.");
                        for (int i = 0; i < reader.FieldCount; i++)
                            snapshot[reader.GetName(i)] = reader.IsDBNull(i) ? null : reader.GetValue(i);
                    }
                }
                snapshot["deleted"] = false;
            }

            string snapshotJson = _json.Serialize(snapshot);
            using (var insert = c.CreateCommand())
            {
                insert.Transaction = tx;
                insert.CommandText = @"INSERT INTO SyncChanges
(SyncId,ChangeType,RowVersion,SnapshotJson,ChangedAtUtc)
VALUES(@syncId,@type,@version,@snapshot,@changedAt)";
                insert.Parameters.AddWithValue("@syncId", request.AppointmentId);
                insert.Parameters.AddWithValue("@type", changeType);
                insert.Parameters.AddWithValue("@version", rowVersion);
                insert.Parameters.AddWithValue("@snapshot", snapshotJson);
                insert.Parameters.AddWithValue("@changedAt",
                    DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture));
                insert.ExecuteNonQuery();
            }
        }

        private string CreateReplayResponse(string storedResponse)
        {
            // Keep the original committed result immutable in SyncOperations.
            var response = _json.DeserializeObject(storedResponse) as Dictionary<string, object>;
            if (response == null) throw new InvalidOperationException("Phản hồi idempotency đã lưu không hợp lệ.");
            response["replayed"] = true;
            return _json.Serialize(response);
        }

        private static bool TryGetOperation(SQLiteConnection c, SQLiteTransaction tx, string id,
            out string clientId, out string hash, out string response)
        {
            clientId = hash = response = null;
            using (var cmd = c.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = "SELECT ClientId,RequestHash,ResponseJson FROM SyncOperations WHERE OperationId=@id";
                cmd.Parameters.AddWithValue("@id", id);
                using (var r = cmd.ExecuteReader())
                {
                    if (!r.Read()) return false;
                    clientId = Convert.ToString(r["ClientId"]);
                    hash = Convert.ToString(r["RequestHash"]);
                    response = Convert.ToString(r["ResponseJson"]);
                    return true;
                }
            }
        }

        private static bool HasTombstone(SQLiteConnection c, SQLiteTransaction tx, string syncId)
        {
            using (var cmd = c.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = "SELECT 1 FROM SyncTombstones WHERE SyncId=@id LIMIT 1";
                cmd.Parameters.AddWithValue("@id", syncId);
                return cmd.ExecuteScalar() != null;
            }
        }

        private static void ApplyCreate(SQLiteConnection c, SQLiteTransaction tx, SyncOperationRequest q)
        {
            using (var exists = c.CreateCommand())
            {
                exists.Transaction = tx;
                exists.CommandText = "SELECT 1 FROM Appointments WHERE SyncId=@id LIMIT 1";
                exists.Parameters.AddWithValue("@id", q.AppointmentId);
                if (exists.ExecuteScalar() != null)
                    throw new SyncOperationConflictException("SyncId đã tồn tại trên máy chủ.");
            }

            using (var cmd = c.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = @"INSERT INTO Appointments
(PatientCode,PatientName,Department,ExamCode,ServiceName,InjectionStatus,AppointmentDate,Shift,Status,CreatedAt,ReturnedAt,SyncId,RowVersion)
VALUES(@patientCode,@patientName,@department,@examCode,@serviceName,@injectionStatus,@appointmentDate,@shift,'Đã hẹn',@createdAt,NULL,@syncId,1)";
                AddPayload(cmd, q.Payload, "patientCode", "patientName", "department", "examCode",
                    "serviceName", "injectionStatus", "appointmentDate", "shift", "createdAt");
                cmd.Parameters.AddWithValue("@syncId", q.AppointmentId);
                cmd.ExecuteNonQuery();
            }
            WriteAudit(c, tx, q.AppointmentId, "Tạo lịch", "Đồng bộ từ máy trạm");
        }

        private static long ApplyChange(SQLiteConnection c, SQLiteTransaction tx, SyncOperationRequest q)
        {
            long expected = q.ExpectedRowVersion.Value;
            using (var cmd = c.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = @"UPDATE Appointments SET AppointmentDate=@date,Shift=@shift,RowVersion=RowVersion+1
WHERE SyncId=@syncId AND Status='Đã hẹn' AND RowVersion=@expected";
                cmd.Parameters.AddWithValue("@date", Value(q.Payload, "appointmentDate"));
                cmd.Parameters.AddWithValue("@shift", Value(q.Payload, "shift"));
                cmd.Parameters.AddWithValue("@syncId", q.AppointmentId);
                cmd.Parameters.AddWithValue("@expected", expected);
                if (cmd.ExecuteNonQuery() != 1)
                    throw new SyncOperationConflictException("Lịch đã thay đổi hoặc không còn ở trạng thái Đã hẹn.");
            }
            WriteAudit(c, tx, q.AppointmentId, "Đổi lịch", "Đồng bộ từ máy trạm");
            return expected + 1;
        }

        private static long ApplyReturn(SQLiteConnection c, SQLiteTransaction tx, SyncOperationRequest q)
        {
            long expected = q.ExpectedRowVersion.Value;
            using (var cmd = c.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = @"UPDATE Appointments SET Status='Đã trả lịch',ReturnedAt=@returnedAt,RowVersion=RowVersion+1
WHERE SyncId=@syncId AND Status='Đã hẹn' AND RowVersion=@expected";
                cmd.Parameters.AddWithValue("@returnedAt", Value(q.Payload, "returnedAt"));
                cmd.Parameters.AddWithValue("@syncId", q.AppointmentId);
                cmd.Parameters.AddWithValue("@expected", expected);
                if (cmd.ExecuteNonQuery() != 1)
                    throw new SyncOperationConflictException("Lịch đã thay đổi hoặc đã được trả trước đó.");
            }
            WriteAudit(c, tx, q.AppointmentId, "Trả lịch", "Đồng bộ từ máy trạm");
            return expected + 1;
        }

        private static long ApplyDelete(SQLiteConnection c, SQLiteTransaction tx, SyncOperationRequest q, string clientId)
        {
            long expected = q.ExpectedRowVersion.Value;
            long localId;
            using (var find = c.CreateCommand())
            {
                find.Transaction = tx;
                find.CommandText = "SELECT Id FROM Appointments WHERE SyncId=@syncId AND RowVersion=@expected";
                find.Parameters.AddWithValue("@syncId", q.AppointmentId);
                find.Parameters.AddWithValue("@expected", expected);
                object value = find.ExecuteScalar();
                if (value == null || value == DBNull.Value)
                    throw new SyncOperationConflictException("Lịch không tồn tại hoặc RowVersion đã thay đổi.");
                localId = Convert.ToInt64(value);
            }

            using (var tombstone = c.CreateCommand())
            {
                tombstone.Transaction = tx;
                tombstone.CommandText = @"INSERT INTO SyncTombstones(SyncId,DeletedAtUtc,RowVersion,DeletedByClientId)
VALUES(@syncId,@deletedAt,@version,@clientId)";
                tombstone.Parameters.AddWithValue("@syncId", q.AppointmentId);
                tombstone.Parameters.AddWithValue("@deletedAt", Value(q.Payload, "deletedAt"));
                tombstone.Parameters.AddWithValue("@version", expected + 1);
                tombstone.Parameters.AddWithValue("@clientId", clientId);
                tombstone.ExecuteNonQuery();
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
                delete.CommandText = "DELETE FROM Appointments WHERE Id=@id AND RowVersion=@version";
                delete.Parameters.AddWithValue("@id", localId);
                delete.Parameters.AddWithValue("@version", expected);
                if (delete.ExecuteNonQuery() != 1)
                    throw new SyncOperationConflictException("Lịch đã thay đổi trong khi xóa.");
            }
            return expected + 1;
        }

        private static void WriteAudit(SQLiteConnection c, SQLiteTransaction tx, string syncId, string action, string note)
        {
            long id;
            using (var find = c.CreateCommand())
            {
                find.Transaction = tx;
                find.CommandText = "SELECT Id FROM Appointments WHERE SyncId=@syncId";
                find.Parameters.AddWithValue("@syncId", syncId);
                object value = find.ExecuteScalar();
                if (value == null || value == DBNull.Value) return;
                id = Convert.ToInt64(value);
            }
            using (var cmd = c.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = "INSERT INTO AuditLog(AppointmentId,Action,ActionAt,Note) VALUES(@id,@action,@at,@note)";
                cmd.Parameters.AddWithValue("@id", id);
                cmd.Parameters.AddWithValue("@action", action);
                cmd.Parameters.AddWithValue("@at", DateTime.Now.ToString("s"));
                cmd.Parameters.AddWithValue("@note", note);
                cmd.ExecuteNonQuery();
            }
        }

        private static void AddPayload(SQLiteCommand cmd, IDictionary<string, object> p, params string[] keys)
        {
            foreach (string key in keys) cmd.Parameters.AddWithValue("@" + key, Value(p, key));
        }

        private static string Value(IDictionary<string, object> p, string key)
        {
            object value;
            if (!p.TryGetValue(key, out value) || value == null || value == DBNull.Value)
                throw new InvalidOperationException("Payload thiếu trường đã được xác thực: " + key);
            return Convert.ToString(value, CultureInfo.InvariantCulture);
        }
    }

    public sealed class SyncOperationResult
    {
        public string ResponseJson { get; private set; }
        public bool Replayed { get; private set; }
        public SyncOperationResult(string responseJson, bool replayed)
        {
            ResponseJson = responseJson;
            Replayed = replayed;
        }
    }

    public sealed class SyncOperationConflictException : Exception
    {
        public SyncOperationConflictException(string message) : base(message) { }
    }
}
