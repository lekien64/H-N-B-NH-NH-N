
using System;
using System.Data;
using System.Data.SQLite;
using System.IO;
using System.Security.Cryptography;
using PatientAppointmentManager.Models;

namespace PatientAppointmentManager.Data
{
    public static class Database
    {
        private static readonly string Folder =
            Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "PatientAppointmentManager");

        private static readonly string DbPath =
            Path.Combine(Folder, "appointments.db");

        private static string ConnectionString =>
            "Data Source=" + DbPath + ";Version=3;";

        public static void Initialize()
        {
            Directory.CreateDirectory(Folder);

            if (!File.Exists(DbPath))
                SQLiteConnection.CreateFile(DbPath);

            using (var c = new SQLiteConnection(ConnectionString))
            {
                c.Open();

                using (var cmd = c.CreateCommand())
                {
                    cmd.CommandText = @"
CREATE TABLE IF NOT EXISTS Appointments(
    Id INTEGER PRIMARY KEY AUTOINCREMENT,
    PatientCode TEXT NOT NULL,
    PatientName TEXT NOT NULL,
    Department TEXT NOT NULL DEFAULT '',
    ExamCode TEXT NOT NULL DEFAULT '',
    ServiceName TEXT NOT NULL DEFAULT '',
    InjectionStatus TEXT NOT NULL DEFAULT '',
    AppointmentDate TEXT NOT NULL,
    Shift TEXT NOT NULL,
    Status TEXT NOT NULL DEFAULT 'Đã hẹn',
    CreatedAt TEXT NOT NULL,
    ReturnedAt TEXT NULL
);

CREATE INDEX IF NOT EXISTS IX_Appointments_Patient
ON Appointments(PatientCode);

CREATE INDEX IF NOT EXISTS IX_Appointments_Date
ON Appointments(AppointmentDate);

CREATE TABLE IF NOT EXISTS SavedLogins(
    Host TEXT PRIMARY KEY,
    ProtectedData TEXT NOT NULL,
    UpdatedAt TEXT NOT NULL
);

CREATE TABLE IF NOT EXISTS BrowserHistory(
    Id INTEGER PRIMARY KEY AUTOINCREMENT,
    Url TEXT NOT NULL UNIQUE,
    LastVisited TEXT NOT NULL
);

CREATE TABLE IF NOT EXISTS AuditLog(
    Id INTEGER PRIMARY KEY AUTOINCREMENT,
    AppointmentId INTEGER NOT NULL,
    Action TEXT NOT NULL,
    ActionAt TEXT NOT NULL,
    Note TEXT NOT NULL DEFAULT ''
);
CREATE TABLE IF NOT EXISTS SyncClientIdentity(
    Id INTEGER PRIMARY KEY CHECK(Id=1),
    ClientId TEXT NOT NULL
);
CREATE TABLE IF NOT EXISTS Outbox(
    Sequence INTEGER PRIMARY KEY AUTOINCREMENT,
    OperationId TEXT NOT NULL UNIQUE,
    ClientId TEXT NOT NULL,
    AppointmentId TEXT NOT NULL,
    OperationType INTEGER NOT NULL,
    ProtectedPayload BLOB NOT NULL,
    ProtectedRequestBody BLOB NULL,
    ExpectedRowVersion INTEGER NULL,
    CreatedAtUtc TEXT NOT NULL,
    AttemptCount INTEGER NOT NULL DEFAULT 0,
    State INTEGER NOT NULL DEFAULT 0,
    LastError TEXT NOT NULL DEFAULT ''
);
CREATE INDEX IF NOT EXISTS IX_Outbox_StateSequence ON Outbox(State, Sequence);
CREATE TABLE IF NOT EXISTS SyncConflicts(
    OperationId TEXT PRIMARY KEY,
    AppointmentId TEXT NOT NULL,
    DetectedAtUtc TEXT NOT NULL,
    ServerSnapshotJson TEXT NULL,
    Message TEXT NOT NULL
);
CREATE TABLE IF NOT EXISTS SyncClients(
    ClientId TEXT PRIMARY KEY,
    DisplayName TEXT NOT NULL,
    TokenHash TEXT NOT NULL UNIQUE,
    IsRevoked INTEGER NOT NULL DEFAULT 0,
    CreatedAtUtc TEXT NOT NULL,
    LastSeenAtUtc TEXT NULL
);
CREATE TABLE IF NOT EXISTS SyncOperations(
    OperationId TEXT PRIMARY KEY,
    ClientId TEXT NOT NULL,
    AppointmentSyncId TEXT NOT NULL,
    OperationType INTEGER NOT NULL,
    RequestHash TEXT NOT NULL,
    ResponseJson TEXT NOT NULL,
    AppliedAtUtc TEXT NOT NULL
);
CREATE INDEX IF NOT EXISTS IX_SyncOperations_Appointment
ON SyncOperations(AppointmentSyncId, AppliedAtUtc);
CREATE TABLE IF NOT EXISTS SyncTombstones(
    SyncId TEXT PRIMARY KEY,
    DeletedAtUtc TEXT NOT NULL,
    RowVersion INTEGER NOT NULL,
    DeletedByClientId TEXT NOT NULL
);
CREATE TABLE IF NOT EXISTS SyncChanges(
    Sequence INTEGER PRIMARY KEY AUTOINCREMENT,
    SyncId TEXT NOT NULL,
    ChangeType TEXT NOT NULL,
    RowVersion INTEGER NOT NULL,
    SnapshotJson TEXT NOT NULL,
    ChangedAtUtc TEXT NOT NULL
);
CREATE INDEX IF NOT EXISTS IX_SyncChanges_Sequence ON SyncChanges(Sequence);
CREATE TABLE IF NOT EXISTS SyncAdminAudit(
    Id INTEGER PRIMARY KEY AUTOINCREMENT,
    Action TEXT NOT NULL,
    ActionAtUtc TEXT NOT NULL,
    MachineName TEXT NOT NULL,
    AffectedCount INTEGER NOT NULL DEFAULT 0,
    Details TEXT NOT NULL DEFAULT ''
);";
                    cmd.ExecuteNonQuery();
                }

                using (var identity = c.CreateCommand())
                {
                    identity.CommandText = "INSERT OR IGNORE INTO SyncClientIdentity(Id,ClientId) VALUES(1,@id)";
                    identity.Parameters.AddWithValue("@id", Guid.NewGuid().ToString("D"));
                    identity.ExecuteNonQuery();
                }

                if (!ColumnExists(c, "Outbox", "ProtectedRequestBody"))
                {
                    using (var cmd = c.CreateCommand())
                    {
                        cmd.CommandText = "ALTER TABLE Outbox ADD COLUMN ProtectedRequestBody BLOB NULL";
                        cmd.ExecuteNonQuery();
                    }
                }

                if (!ColumnExists(c, "Appointments", "Department"))
                {
                    using (var cmd = c.CreateCommand())
                    {
                        cmd.CommandText =
                            "ALTER TABLE Appointments ADD COLUMN Department TEXT NOT NULL DEFAULT ''";
                        cmd.ExecuteNonQuery();
                    }
                }

                if (!ColumnExists(c, "Appointments", "InjectionStatus"))
                {
                    using (var cmd = c.CreateCommand())
                    {
                        cmd.CommandText =
                            "ALTER TABLE Appointments ADD COLUMN InjectionStatus TEXT NOT NULL DEFAULT ''";
                        cmd.ExecuteNonQuery();
                    }
                }

                // SQLite integer Id is local to each database; SyncId is the cross-machine identity.
                if (!ColumnExists(c, "Appointments", "SyncId"))
                {
                    using (var cmd = c.CreateCommand())
                    {
                        cmd.CommandText = "ALTER TABLE Appointments ADD COLUMN SyncId TEXT NULL";
                        cmd.ExecuteNonQuery();
                    }
                }

                if (!ColumnExists(c, "Appointments", "RowVersion"))
                {
                    using (var cmd = c.CreateCommand())
                    {
                        cmd.CommandText = "ALTER TABLE Appointments ADD COLUMN RowVersion INTEGER NOT NULL DEFAULT 1";
                        cmd.ExecuteNonQuery();
                    }
                }

                var missingSyncIds = new System.Collections.Generic.List<long>();
                using (var find = c.CreateCommand())
                {
                    find.CommandText = "SELECT Id FROM Appointments WHERE SyncId IS NULL OR TRIM(SyncId)=''";
                    using (var reader = find.ExecuteReader())
                        while (reader.Read()) missingSyncIds.Add(Convert.ToInt64(reader[0]));
                }

                foreach (long appointmentId in missingSyncIds)
                {
                    using (var update = c.CreateCommand())
                    {
                        update.CommandText = "UPDATE Appointments SET SyncId=@syncId WHERE Id=@id AND (SyncId IS NULL OR TRIM(SyncId)='')";
                        update.Parameters.AddWithValue("@syncId", Guid.NewGuid().ToString("D"));
                        update.Parameters.AddWithValue("@id", appointmentId);
                        update.ExecuteNonQuery();
                    }
                }

                using (var index = c.CreateCommand())
                {
                    index.CommandText = "CREATE UNIQUE INDEX IF NOT EXISTS UX_Appointments_SyncId ON Appointments(SyncId)";
                    index.ExecuteNonQuery();
                }
            }
        }

        public static string GetSyncClientId()
        {
            using (var c = new SQLiteConnection(ConnectionString))
            using (var find = c.CreateCommand())
            {
                c.Open();
                find.CommandText = "SELECT ClientId FROM SyncClientIdentity WHERE Id=1";
                object value = find.ExecuteScalar();
                if (value == null || value == DBNull.Value)
                    throw new InvalidOperationException("Chưa khởi tạo mã máy khách đồng bộ. Hãy khởi động lại ứng dụng.");
                return Convert.ToString(value);
            }
        }

        private static byte[] GetSyncEntropy(string clientId)
        {
            return System.Text.Encoding.UTF8.GetBytes("SoHenCT.OfflineSync.v1|" + clientId);
        }

        private static string SerializeSyncPayload(object payload)
        {
            return new System.Web.Script.Serialization.JavaScriptSerializer().Serialize(payload);
        }

        private static void EnqueueSync(SQLiteConnection c, SQLiteTransaction tx, string syncId,
            PatientAppointmentManager.LanSync.OfflineOperationType type, object payload, long? expectedVersion)
        {
            string clientId = GetSyncClientId();
            PatientAppointmentManager.LanSync.OfflineSyncStore.EnqueueInTransaction(
                c, tx, GetSyncEntropy(clientId), Guid.NewGuid().ToString("D"), clientId,
                syncId, type, SerializeSyncPayload(payload), expectedVersion);
        }

        private static bool ColumnExists(
            SQLiteConnection connection,
            string tableName,
            string columnName)
        {
            using (var cmd = connection.CreateCommand())
            {
                cmd.CommandText = "PRAGMA table_info(" + tableName + ")";

                using (var reader = cmd.ExecuteReader())
                {
                    while (reader.Read())
                    {
                        if (string.Equals(
                            Convert.ToString(reader["name"]),
                            columnName,
                            StringComparison.OrdinalIgnoreCase))
                            return true;
                    }
                }
            }

            return false;
        }



        public static void SaveProtectedLogin(string host, string protectedData)
        {
            using (var c = new SQLiteConnection(ConnectionString))
            {
                c.Open();
                using (var cmd = c.CreateCommand())
                {
                    cmd.CommandText = @"INSERT OR REPLACE INTO SavedLogins(Host, ProtectedData, UpdatedAt)
VALUES(@host, @data, @updated)";
                    cmd.Parameters.AddWithValue("@host", host);
                    cmd.Parameters.AddWithValue("@data", protectedData);
                    cmd.Parameters.AddWithValue("@updated", DateTime.Now.ToString("s"));
                    cmd.ExecuteNonQuery();
                }
            }
        }

        public static string GetProtectedLogin(string host)
        {
            using (var c = new SQLiteConnection(ConnectionString))
            {
                c.Open();
                using (var cmd = c.CreateCommand())
                {
                    cmd.CommandText = "SELECT ProtectedData FROM SavedLogins WHERE Host=@host";
                    cmd.Parameters.AddWithValue("@host", host);
                    object value = cmd.ExecuteScalar();
                    return value == null || value == DBNull.Value ? null : Convert.ToString(value);
                }
            }
        }

        public static void DeleteProtectedLogin(string host)
        {
            using (var c = new SQLiteConnection(ConnectionString))
            {
                c.Open();
                using (var cmd = c.CreateCommand())
                {
                    cmd.CommandText = "DELETE FROM SavedLogins WHERE Host=@host";
                    cmd.Parameters.AddWithValue("@host", host);
                    cmd.ExecuteNonQuery();
                }
            }
        }

        public static void SaveBrowserHistory(string url)
        {
            if (string.IsNullOrWhiteSpace(url) || url == "about:blank") return;
            using (var c = new SQLiteConnection(ConnectionString))
            {
                c.Open();
                using (var cmd = c.CreateCommand())
                {
                    cmd.CommandText = @"INSERT OR REPLACE INTO BrowserHistory(Url, LastVisited)
VALUES(@url, @visited)";
                    cmd.Parameters.AddWithValue("@url", url.Trim());
                    cmd.Parameters.AddWithValue("@visited", DateTime.Now.ToString("s"));
                    cmd.ExecuteNonQuery();
                }
            }
        }

        public static System.Collections.Generic.List<string> GetBrowserHistory(int limit)
        {
            var result = new System.Collections.Generic.List<string>();
            using (var c = new SQLiteConnection(ConnectionString))
            {
                c.Open();
                using (var cmd = c.CreateCommand())
                {
                    cmd.CommandText = "SELECT Url FROM BrowserHistory ORDER BY LastVisited DESC LIMIT @limit";
                    cmd.Parameters.AddWithValue("@limit", Math.Max(1, limit));
                    using (var reader = cmd.ExecuteReader())
                        while (reader.Read()) result.Add(Convert.ToString(reader[0]));
                }
            }
            return result;
        }

        public static bool HasActiveAppointment(
            string patientCode,
            string examCode)
        {
            using (var c = new SQLiteConnection(ConnectionString))
            {
                c.Open();

                using (var cmd = c.CreateCommand())
                {
                    cmd.CommandText = @"
SELECT COUNT(*)
FROM Appointments
WHERE PatientCode = @p
AND Status = 'Đã hẹn'
AND (@e = '' OR ExamCode = @e)";

                    cmd.Parameters.AddWithValue("@p", patientCode ?? "");
                    cmd.Parameters.AddWithValue("@e", examCode ?? "");

                    return Convert.ToInt32(cmd.ExecuteScalar()) > 0;
                }
            }
        }

        public static Appointment FindActiveAppointment(string patientCode, string receiptCode)
        {
            using (var c = new SQLiteConnection(ConnectionString))
            {
                c.Open();
                using (var cmd = c.CreateCommand())
                {
                    cmd.CommandText = @"SELECT Id, SyncId, RowVersion, PatientCode, PatientName, Department, ExamCode, ServiceName, InjectionStatus, AppointmentDate, Shift, Status, CreatedAt
FROM Appointments WHERE PatientCode=@p AND ExamCode=@e AND Status='Đã hẹn' ORDER BY Id DESC LIMIT 1";
                    cmd.Parameters.AddWithValue("@p", patientCode ?? "");
                    cmd.Parameters.AddWithValue("@e", receiptCode ?? "");
                    using (var reader = cmd.ExecuteReader())
                    {
                        if (!reader.Read()) return null;
                        return new Appointment
                        {
                            Id = Convert.ToInt64(reader["Id"]),
                            SyncId = Convert.ToString(reader["SyncId"]),
                            RowVersion = Convert.ToInt64(reader["RowVersion"]),
                            PatientCode = Convert.ToString(reader["PatientCode"]),
                            PatientName = Convert.ToString(reader["PatientName"]),
                            Department = Convert.ToString(reader["Department"]),
                            ExamCode = Convert.ToString(reader["ExamCode"]),
                            ServiceName = Convert.ToString(reader["ServiceName"]),
                            InjectionStatus = Convert.ToString(reader["InjectionStatus"]),
                            AppointmentDate = DateTime.Parse(Convert.ToString(reader["AppointmentDate"])),
                            Shift = Convert.ToString(reader["Shift"]),
                            Status = Convert.ToString(reader["Status"]),
                            CreatedAt = DateTime.Parse(Convert.ToString(reader["CreatedAt"]))
                        };
                    }
                }
            }
        }

        public static Appointment FindLatestAppointment(string patientCode, string receiptCode)
        {
            using (var c = new SQLiteConnection(ConnectionString))
            {
                c.Open();
                using (var cmd = c.CreateCommand())
                {
                    cmd.CommandText = @"SELECT Id, SyncId, RowVersion, PatientCode, PatientName, Department, ExamCode, ServiceName, InjectionStatus, AppointmentDate, Shift, Status, CreatedAt
FROM Appointments WHERE PatientCode=@p AND ExamCode=@e ORDER BY Id DESC LIMIT 1";
                    cmd.Parameters.AddWithValue("@p", patientCode ?? "");
                    cmd.Parameters.AddWithValue("@e", receiptCode ?? "");
                    using (var reader = cmd.ExecuteReader())
                    {
                        if (!reader.Read()) return null;
                        return new Appointment
                        {
                            Id = Convert.ToInt64(reader["Id"]),
                            SyncId = Convert.ToString(reader["SyncId"]),
                            RowVersion = Convert.ToInt64(reader["RowVersion"]),
                            PatientCode = Convert.ToString(reader["PatientCode"]),
                            PatientName = Convert.ToString(reader["PatientName"]),
                            Department = Convert.ToString(reader["Department"]),
                            ExamCode = Convert.ToString(reader["ExamCode"]),
                            ServiceName = Convert.ToString(reader["ServiceName"]),
                            InjectionStatus = Convert.ToString(reader["InjectionStatus"]),
                            AppointmentDate = DateTime.Parse(Convert.ToString(reader["AppointmentDate"])),
                            Shift = Convert.ToString(reader["Shift"]),
                            Status = Convert.ToString(reader["Status"]),
                            CreatedAt = DateTime.Parse(Convert.ToString(reader["CreatedAt"]))
                        };
                    }
                }
            }
        }

        public static void Add(Appointment a)
        {
            if (a == null)
                throw new ArgumentNullException(nameof(a));

            using (var c = new SQLiteConnection(ConnectionString))
            {
                c.Open();

                using (var tx = c.BeginTransaction())
                using (var cmd = c.CreateCommand())
                {
                    cmd.Transaction = tx;

                    cmd.CommandText = @"
INSERT INTO Appointments
(
    SyncId, PatientCode, PatientName, Department,
    ExamCode, ServiceName, InjectionStatus, AppointmentDate,
    Shift, Status, CreatedAt, RowVersion
)
VALUES
(
    @syncId, @p, @n, @department,
    @e, @s, @injection, @d,
    @h, 'Đã hẹn', @now, 1
)";

                    if (string.IsNullOrWhiteSpace(a.SyncId))
                        a.SyncId = Guid.NewGuid().ToString("D");
                    cmd.Parameters.AddWithValue("@syncId", a.SyncId);
                    cmd.Parameters.AddWithValue("@p", a.PatientCode ?? "");
                    cmd.Parameters.AddWithValue("@n", a.PatientName ?? "");
                    cmd.Parameters.AddWithValue("@department", a.Department ?? "");
                    cmd.Parameters.AddWithValue("@e", a.ExamCode ?? "");
                    cmd.Parameters.AddWithValue("@s", a.ServiceName ?? "");
                    cmd.Parameters.AddWithValue("@injection", a.InjectionStatus ?? "");
                    cmd.Parameters.AddWithValue("@d", a.AppointmentDate.ToString("yyyy-MM-dd"));
                    cmd.Parameters.AddWithValue("@h", a.Shift ?? "");
                    cmd.Parameters.AddWithValue("@now", DateTime.Now.ToString("s"));

                    cmd.ExecuteNonQuery();
                    EnqueueSync(c, tx, a.SyncId,
                        PatientAppointmentManager.LanSync.OfflineOperationType.CreateAppointment,
                        new {
                            syncId = a.SyncId, patientCode = a.PatientCode ?? "", patientName = a.PatientName ?? "",
                            department = a.Department ?? "", examCode = a.ExamCode ?? "", serviceName = a.ServiceName ?? "",
                            injectionStatus = a.InjectionStatus ?? "", appointmentDate = a.AppointmentDate.ToString("yyyy-MM-dd"),
                            shift = a.Shift ?? "", status = "Đã hẹn", createdAt = DateTime.Now.ToString("s"), rowVersion = 1
                        }, null);
                    tx.Commit();
                }
            }
        }

        // Phân loại tiêm dựa trên tên dịch vụ.
        private static bool IsInjectionService(string serviceName)
        {
            string name = serviceName ?? "";

            bool explicitlyNoInjection =
                name.IndexOf("không tiêm", StringComparison.OrdinalIgnoreCase) >= 0 ||
                name.IndexOf("khong tiem", StringComparison.OrdinalIgnoreCase) >= 0 ||
                name.IndexOf("không sử dụng thuốc cản quang", StringComparison.OrdinalIgnoreCase) >= 0 ||
                name.IndexOf("không dùng thuốc cản quang", StringComparison.OrdinalIgnoreCase) >= 0 ||
                name.IndexOf("khong su dung thuoc can quang", StringComparison.OrdinalIgnoreCase) >= 0;

            if (explicitlyNoInjection)
                return false;

            return
                name.IndexOf("tiêm", StringComparison.OrdinalIgnoreCase) >= 0 ||
                name.IndexOf("tiem", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static bool IsExplicitlyNoInjection(string serviceName)
        {
            string name = serviceName ?? "";

            return
                name.IndexOf("không tiêm", StringComparison.OrdinalIgnoreCase) >= 0 ||
                name.IndexOf("khong tiem", StringComparison.OrdinalIgnoreCase) >= 0 ||
                name.IndexOf("không sử dụng thuốc cản quang", StringComparison.OrdinalIgnoreCase) >= 0 ||
                name.IndexOf("không dùng thuốc cản quang", StringComparison.OrdinalIgnoreCase) >= 0 ||
                name.IndexOf("khong su dung thuoc can quang", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        public static DataTable GetAppointments(
            DateTime from,
            DateTime to,
            string shift,
            bool includeReturned,
            string injectionFilter)
        {
            var table = new DataTable();

            using (var c = new SQLiteConnection(ConnectionString))
            {
                c.Open();

                using (var da = new SQLiteDataAdapter())
                using (var cmd = c.CreateCommand())
                {
                    string sql = @"
SELECT
    Id,
    PatientCode AS 'Mã BN',
    PatientName AS 'Tên bệnh nhân',
    Department AS 'Khoa phòng',
    ExamCode AS 'Mã chỉ định',
    ServiceName AS 'Dịch vụ',
    InjectionStatus AS 'Tiêm thuốc cản quang',
    strftime('%d/%m/%Y', AppointmentDate) AS 'Ngày hẹn',
    date(AppointmentDate) AS AppointmentDateSort,
    InjectionStatus AS InjectionSort,
    strftime('%d/%m/%Y %H:%M', datetime(CreatedAt)) AS 'Ngày tạo lịch',
    datetime(CreatedAt) AS CreatedAtSort,
    TRIM(Shift) AS 'Buổi',
    CASE WHEN Status = 'Đã trả lịch' THEN 'Đã trả hẹn' ELSE Status END AS 'Trạng thái'
FROM Appointments
WHERE date(AppointmentDate) >= date(@from)
AND date(AppointmentDate) <= date(@to)";

                    if (!string.IsNullOrWhiteSpace(shift) && shift != "Cả ngày")
                    {
                        sql += " AND TRIM(Shift) = @shift";
                        cmd.Parameters.AddWithValue("@shift", shift.Trim());
                    }

                    if (!includeReturned)
                        sql += " AND Status = 'Đã hẹn'";

                    sql += @"
ORDER BY
    AppointmentDate,
    CASE TRIM(Shift)
        WHEN 'Sáng' THEN 0
        WHEN 'Chiều' THEN 1
        ELSE 2
    END,
    Id DESC";

                    cmd.CommandText = sql;

                    cmd.Parameters.AddWithValue(
                        "@from", from.Date.ToString("yyyy-MM-dd"));

                    // So sánh theo ngày lịch, không phụ thuộc phần giờ nếu dữ liệu cũ có lưu kèm giờ.
                    // Ngày kết thúc là bao gồm: 20/11 đến 21/11 chỉ lấy ngày 20 và 21.
                    cmd.Parameters.AddWithValue(
                        "@to", to.Date.ToString("yyyy-MM-dd"));

                    da.SelectCommand = cmd;
                    da.Fill(table);
                }
            }

            // Lọc tiêm sau khi lấy dữ liệu từ SQLite.
            // Cách này hỗ trợ chữ tiếng Việt có dấu và không dấu.
            if (string.IsNullOrWhiteSpace(injectionFilter) ||
                injectionFilter == "Tất cả")
                return table;

            DataTable filtered = table.Clone();

            foreach (DataRow row in table.Rows)
            {
                string service = Convert.ToString(row["Dịch vụ"]);
                string explicitStatus = table.Columns.Contains("Tiêm thuốc cản quang")
                    ? Convert.ToString(row["Tiêm thuốc cản quang"]) : "";

                bool isInjection = explicitStatus == "Có tiêm" ||
                    (string.IsNullOrWhiteSpace(explicitStatus) && IsInjectionService(service));
                bool isNoInjection = explicitStatus == "Không tiêm" ||
                    (string.IsNullOrWhiteSpace(explicitStatus) && IsExplicitlyNoInjection(service));
                bool isUnknown = explicitStatus == "Chưa xác định" ||
                    (!isInjection && !isNoInjection);

                if (injectionFilter == "Có tiêm" && isInjection)
                    filtered.ImportRow(row);
                else if (injectionFilter == "Không tiêm" && isNoInjection)
                    filtered.ImportRow(row);
                else if (injectionFilter == "Chưa xác định" && isUnknown)
                    filtered.ImportRow(row);
            }

            return filtered;
        }

        public static void UpdateAppointmentSchedule(long id, DateTime appointmentDate, string shift)
        {
            using (var c = new SQLiteConnection(ConnectionString))
            {
                c.Open();
                using (var tx = c.BeginTransaction())
                using (var cmd = c.CreateCommand())
                {
                    cmd.Transaction = tx;
                    string syncId;
                    long expectedVersion;
                    using (var current = c.CreateCommand())
                    {
                        current.Transaction = tx;
                        current.CommandText = "SELECT SyncId, RowVersion FROM Appointments WHERE Id=@id AND Status='Đã hẹn'";
                        current.Parameters.AddWithValue("@id", id);
                        using (var reader = current.ExecuteReader())
                        {
                            if (!reader.Read()) throw new InvalidOperationException("Lịch không còn hiệu lực hoặc đã được trả hẹn.");
                            syncId = Convert.ToString(reader["SyncId"]);
                            expectedVersion = Convert.ToInt64(reader["RowVersion"]);
                        }
                    }
                    cmd.CommandText = @"UPDATE Appointments
SET AppointmentDate=@date, Shift=@shift, RowVersion=RowVersion+1
WHERE Id=@id AND Status='Đã hẹn'";
                    cmd.Parameters.AddWithValue("@date", appointmentDate.Date.ToString("yyyy-MM-dd"));
                    cmd.Parameters.AddWithValue("@shift", shift ?? "");
                    cmd.Parameters.AddWithValue("@id", id);
                    if (cmd.ExecuteNonQuery() == 0)
                        throw new InvalidOperationException("Lịch không còn hiệu lực hoặc đã được trả hẹn.");
                    using (var log = c.CreateCommand())
                    {
                        log.Transaction = tx;
                        log.CommandText = @"INSERT INTO AuditLog(AppointmentId, Action, ActionAt, Note)
VALUES(@id, 'Đổi lịch', @now, @note)";
                        log.Parameters.AddWithValue("@id", id);
                        log.Parameters.AddWithValue("@now", DateTime.Now.ToString("s"));
                        log.Parameters.AddWithValue("@note", appointmentDate.ToString("dd/MM/yyyy") + " - " + (shift ?? ""));
                        log.ExecuteNonQuery();
                    }
                    EnqueueSync(c, tx, syncId,
                        PatientAppointmentManager.LanSync.OfflineOperationType.ChangeAppointment,
                        new { syncId = syncId, appointmentDate = appointmentDate.Date.ToString("yyyy-MM-dd"),
                            shift = shift ?? "", expectedRowVersion = expectedVersion, rowVersion = expectedVersion + 1 },
                        expectedVersion);
                    tx.Commit();
                }
            }
        }


        /// <summary>
        /// Returns a stable revision fingerprint for the current SQLite file.
        /// SmartBackupService uses it to skip backups when the database is unchanged.
        /// </summary>
        public static long GetDataRevision()
        {
            if (!File.Exists(DbPath))
                Initialize();

            using (var stream = new FileStream(
                DbPath, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete))
            using (var sha256 = SHA256.Create())
            {
                byte[] hash = sha256.ComputeHash(stream);
                return BitConverter.ToInt64(hash, 0);
            }
        }

        public static string BackupDatabase()
        {
            Directory.CreateDirectory(Folder);
            string backupFolder = Path.Combine(Folder, "Backups");
            Directory.CreateDirectory(backupFolder);
            string backupPath = Path.Combine(backupFolder,
                "appointments_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + ".db");
            using (var source = new SQLiteConnection(ConnectionString))
            {
                source.Open();
                using (var destination = new SQLiteConnection("Data Source=" + backupPath + ";Version=3;"))
                {
                    destination.Open();
                    source.BackupDatabase(destination, "main", "main", -1, null, 0);
                }
            }
            return backupPath;
        }


        public static void RestoreDatabase(string sourcePath)
        {
            if (string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath))
                throw new FileNotFoundException("Không tìm thấy file sao lưu.", sourcePath);

            using (var check = new SQLiteConnection("Data Source=" + sourcePath + ";Version=3;"))
            {
                check.Open();
                using (var cmd = check.CreateCommand())
                {
                    cmd.CommandText = "PRAGMA integrity_check";
                    string result = Convert.ToString(cmd.ExecuteScalar());
                    if (!string.Equals(result, "ok", StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("File sao lưu không hợp lệ hoặc bị lỗi.");
                }
            }

            SQLiteConnection.ClearAllPools();
            File.Copy(sourcePath, DbPath, true);
            Initialize();
        }

        public static int CountAppointments(DateTime? from, DateTime? to, bool returnedOnly)
        {
            using (var c = new SQLiteConnection(ConnectionString))
            {
                c.Open();
                using (var cmd = c.CreateCommand())
                {
                    string where = " WHERE 1=1 ";
                    if (from.HasValue) where += " AND date(AppointmentDate)>=date(@from) ";
                    if (to.HasValue) where += " AND date(AppointmentDate)<=date(@to) ";
                    if (returnedOnly) where += " AND Status='Đã trả lịch' ";
                    cmd.CommandText = "SELECT COUNT(*) FROM Appointments" + where;
                    if (from.HasValue) cmd.Parameters.AddWithValue("@from", from.Value.ToString("yyyy-MM-dd"));
                    if (to.HasValue) cmd.Parameters.AddWithValue("@to", to.Value.ToString("yyyy-MM-dd"));
                    return Convert.ToInt32(cmd.ExecuteScalar());
                }
            }
        }

        public static int DeleteAppointments(DateTime? from, DateTime? to, bool returnedOnly)
        {
            using (var c = new SQLiteConnection(ConnectionString))
            {
                c.Open();
                using (var tx = c.BeginTransaction())
                using (var cmd = c.CreateCommand())
                {
                    cmd.Transaction = tx;
                    string where = " WHERE 1=1 ";
                    if (from.HasValue) where += " AND date(AppointmentDate)>=date(@from) ";
                    if (to.HasValue) where += " AND date(AppointmentDate)<=date(@to) ";
                    if (returnedOnly) where += " AND Status='Đã trả lịch' ";
                    using (var log = c.CreateCommand())
                    {
                        log.Transaction = tx;
                        log.CommandText = "DELETE FROM AuditLog WHERE AppointmentId IN (SELECT Id FROM Appointments" + where + ")";
                        if (from.HasValue) log.Parameters.AddWithValue("@from", from.Value.ToString("yyyy-MM-dd"));
                        if (to.HasValue) log.Parameters.AddWithValue("@to", to.Value.ToString("yyyy-MM-dd"));
                        log.ExecuteNonQuery();
                    }
                    cmd.CommandText = "DELETE FROM Appointments" + where;
                    if (from.HasValue) cmd.Parameters.AddWithValue("@from", from.Value.ToString("yyyy-MM-dd"));
                    if (to.HasValue) cmd.Parameters.AddWithValue("@to", to.Value.ToString("yyyy-MM-dd"));
                    int count = cmd.ExecuteNonQuery();
                    tx.Commit();
                    return count;
                }
            }
        }

        public static int DeleteAppointment(long id)
        {
            using (var c = new SQLiteConnection(ConnectionString))
            {
                c.Open();
                using (var tx = c.BeginTransaction())
                {
                    string syncId;
                    long expectedVersion;
                    using (var current = c.CreateCommand())
                    {
                        current.Transaction = tx;
                        current.CommandText = "SELECT SyncId, RowVersion FROM Appointments WHERE Id=@id";
                        current.Parameters.AddWithValue("@id", id);
                        using (var reader = current.ExecuteReader())
                        {
                            if (!reader.Read())
                            {
                                tx.Commit();
                                return 0;
                            }
                            syncId = Convert.ToString(reader["SyncId"]);
                            expectedVersion = Convert.ToInt64(reader["RowVersion"]);
                        }
                    }

                    // Queue the tombstone before removing the local row. Both actions
                    // commit atomically, so a failed queue insert cannot lose the delete.
                    EnqueueSync(c, tx, syncId,
                        PatientAppointmentManager.LanSync.OfflineOperationType.DeleteAppointment,
                        new {
                            syncId = syncId,
                            deletedAt = DateTime.UtcNow.ToString("o"),
                            expectedRowVersion = expectedVersion
                        }, expectedVersion);

                    using (var cmd = c.CreateCommand())
                    {
                        cmd.Transaction = tx;
                        cmd.CommandText = "DELETE FROM Appointments WHERE Id=@id";
                        cmd.Parameters.AddWithValue("@id", id);
                        int count = cmd.ExecuteNonQuery();
                        if (count > 0)
                        {
                            using (var log = c.CreateCommand())
                            {
                                log.Transaction = tx;
                                log.CommandText = "DELETE FROM AuditLog WHERE AppointmentId=@id";
                                log.Parameters.AddWithValue("@id", id);
                                log.ExecuteNonQuery();
                            }
                        }
                        tx.Commit();
                        return count;
                    }
                }
            }
        }

        public static void Return(long id)
        {
            using (var c = new SQLiteConnection(ConnectionString))
            {
                c.Open();

                using (var tx = c.BeginTransaction())
                using (var cmd = c.CreateCommand())
                {
                    cmd.Transaction = tx;
                    string syncId;
                    long expectedVersion;
                    using (var current = c.CreateCommand())
                    {
                        current.Transaction = tx;
                        current.CommandText = "SELECT SyncId, RowVersion FROM Appointments WHERE Id=@id AND Status='Đã hẹn'";
                        current.Parameters.AddWithValue("@id", id);
                        using (var reader = current.ExecuteReader())
                        {
                            if (!reader.Read()) throw new InvalidOperationException("Lịch không tồn tại hoặc đã được trả trước đó.");
                            syncId = Convert.ToString(reader["SyncId"]);
                            expectedVersion = Convert.ToInt64(reader["RowVersion"]);
                        }
                    }

                    cmd.CommandText = @"
UPDATE Appointments
SET Status = 'Đã trả lịch',
    ReturnedAt = @now,
    RowVersion = RowVersion + 1
WHERE Id = @id
AND Status = 'Đã hẹn'";

                    cmd.Parameters.AddWithValue("@now", DateTime.Now.ToString("s"));
                    cmd.Parameters.AddWithValue("@id", id);

                    int affected = cmd.ExecuteNonQuery();

                    if (affected == 0)
                    {
                        tx.Rollback();
                        throw new InvalidOperationException(
                            "Lịch không tồn tại hoặc đã được trả trước đó.");
                    }

                    using (var log = c.CreateCommand())
                    {
                        log.Transaction = tx;

                        log.CommandText = @"
INSERT INTO AuditLog
(AppointmentId, Action, ActionAt)
VALUES
(@id, 'Trả lịch', @now)";

                        log.Parameters.AddWithValue("@id", id);
                        log.Parameters.AddWithValue("@now", DateTime.Now.ToString("s"));
                        log.ExecuteNonQuery();
                    }
                    EnqueueSync(c, tx, syncId,
                        PatientAppointmentManager.LanSync.OfflineOperationType.ReturnAppointment,
                        new { syncId = syncId, status = "Đã trả lịch", returnedAt = DateTime.Now.ToString("s"),
                            expectedRowVersion = expectedVersion, rowVersion = expectedVersion + 1 },
                        expectedVersion);
                    tx.Commit();
                }
            }
        }
    }
}
