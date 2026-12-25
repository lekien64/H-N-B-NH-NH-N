
using System;
using System.Data;
using System.Data.SQLite;
using System.IO;
using System.Security.Cryptography;
using PatientAppointmentManager.Models;
using PatientAppointmentManager.Cloud;
using System.Collections.Generic;
using System.Globalization;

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
);";
                    cmd.ExecuteNonQuery();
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

                // Cloud metadata is additive: existing single-machine rows and IDs remain intact.
                if (!ColumnExists(c, "Appointments", "CloudId"))
                {
                    using (var cmd = c.CreateCommand())
                    {
                        cmd.CommandText = "ALTER TABLE Appointments ADD COLUMN CloudId TEXT NULL";
                        cmd.ExecuteNonQuery();
                    }
                }
                if (!ColumnExists(c, "Appointments", "CloudOrganizationId"))
                {
                    using (var cmd = c.CreateCommand())
                    {
                        cmd.CommandText = "ALTER TABLE Appointments ADD COLUMN CloudOrganizationId TEXT NULL";
                        cmd.ExecuteNonQuery();
                    }
                }
                if (!ColumnExists(c, "Appointments", "CloudRowVersion"))
                {
                    using (var cmd = c.CreateCommand())
                    {
                        cmd.CommandText = "ALTER TABLE Appointments ADD COLUMN CloudRowVersion INTEGER NOT NULL DEFAULT 0";
                        cmd.ExecuteNonQuery();
                    }
                }
                if (!ColumnExists(c, "Appointments", "CloudUpdatedAt"))
                {
                    using (var cmd = c.CreateCommand())
                    {
                        cmd.CommandText = "ALTER TABLE Appointments ADD COLUMN CloudUpdatedAt TEXT NULL";
                        cmd.ExecuteNonQuery();
                    }
                }
                using (var cmd = c.CreateCommand())
                {
                    cmd.CommandText = "CREATE UNIQUE INDEX IF NOT EXISTS UX_Appointments_CloudId ON Appointments(CloudId) WHERE CloudId IS NOT NULL";
                    cmd.ExecuteNonQuery();
                }
            }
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



        /// <summary>
        /// Applies a server snapshot to the local read cache. The cloud UUID is the
        /// stable identity; local INTEGER IDs are retained for existing WPF bindings.
        /// It removes stale cloud-mapped rows only within this organization, while
        /// preserving legacy rows and other organizations' caches.
        /// </summary>
        public static void ApplyCloudSnapshot(
            IList<CloudAppointmentRecord> records,
            string organizationId)
        {
            if (records == null) throw new ArgumentNullException(nameof(records));
            if (string.IsNullOrWhiteSpace(organizationId))
                throw new ArgumentException("Thiếu mã tổ chức.", nameof(organizationId));

            using (var c = new SQLiteConnection(ConnectionString))
            {
                c.Open();
                using (var tx = c.BeginTransaction())
                {
                    var seenCloudIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (CloudAppointmentRecord a in records)
                    {
                        if (a == null || string.IsNullOrWhiteSpace(a.CloudId))
                            throw new InvalidOperationException("Bản ghi cloud thiếu ID ổn định.");
                        if (!string.Equals(a.OrganizationId, organizationId, StringComparison.OrdinalIgnoreCase))
                            throw new InvalidOperationException("Snapshot chứa lịch ngoài tổ chức đang chọn.");
                        if (!seenCloudIds.Add(a.CloudId))
                            throw new InvalidOperationException("Snapshot chứa ID lịch trùng lặp.");

                        long? localId = null;
                        using (var find = c.CreateCommand())
                        {
                            find.Transaction = tx;
                            find.CommandText = "SELECT Id FROM Appointments WHERE CloudId=@cloudId LIMIT 1";
                            find.Parameters.AddWithValue("@cloudId", a.CloudId);
                            object value = find.ExecuteScalar();
                            if (value != null && value != DBNull.Value)
                                localId = Convert.ToInt64(value, CultureInfo.InvariantCulture);
                        }

                        using (var cmd = c.CreateCommand())
                        {
                            cmd.Transaction = tx;
                            if (localId.HasValue)
                            {
                                cmd.CommandText = @"
UPDATE Appointments SET
 PatientCode=@p, PatientName=@n, Department=@department, ExamCode=@e,
 ServiceName=@service, InjectionStatus=@injection, AppointmentDate=@date,
 Shift=@shift, Status=@status, CreatedAt=@created, ReturnedAt=@returned,
 CloudOrganizationId=@org, CloudRowVersion=@version, CloudUpdatedAt=@updated
WHERE Id=@id AND CloudId=@cloudId";
                                cmd.Parameters.AddWithValue("@id", localId.Value);
                            }
                            else
                            {
                                cmd.CommandText = @"
INSERT INTO Appointments
(PatientCode, PatientName, Department, ExamCode, ServiceName, InjectionStatus,
 AppointmentDate, Shift, Status, CreatedAt, ReturnedAt, CloudId,
 CloudOrganizationId, CloudRowVersion, CloudUpdatedAt)
VALUES
(@p, @n, @department, @e, @service, @injection, @date, @shift, @status,
 @created, @returned, @cloudId, @org, @version, @updated)";
                            }

                            cmd.Parameters.AddWithValue("@p", a.PatientCode ?? "");
                            cmd.Parameters.AddWithValue("@n", a.PatientName ?? "");
                            cmd.Parameters.AddWithValue("@department", a.Department ?? "");
                            cmd.Parameters.AddWithValue("@e", a.ExamCode ?? "");
                            cmd.Parameters.AddWithValue("@service", a.ServiceName ?? "");
                            cmd.Parameters.AddWithValue("@injection", string.IsNullOrWhiteSpace(a.InjectionStatus)
                                ? "Chưa xác định" : a.InjectionStatus);
                            cmd.Parameters.AddWithValue("@date", a.AppointmentDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
                            cmd.Parameters.AddWithValue("@shift", a.Shift ?? "");
                            cmd.Parameters.AddWithValue("@status", a.Status ?? "Đã hẹn");
                            cmd.Parameters.AddWithValue("@created", a.CreatedAt.ToString("o", CultureInfo.InvariantCulture));
                            cmd.Parameters.AddWithValue("@returned", a.ReturnedAt.HasValue
                                ? (object)a.ReturnedAt.Value.ToString("o", CultureInfo.InvariantCulture) : DBNull.Value);
                            cmd.Parameters.AddWithValue("@cloudId", a.CloudId);
                            cmd.Parameters.AddWithValue("@org", organizationId);
                            cmd.Parameters.AddWithValue("@version", a.RowVersion);
                            cmd.Parameters.AddWithValue("@updated", a.UpdatedAt.ToString("o", CultureInfo.InvariantCulture));
                            cmd.ExecuteNonQuery();
                        }
                    }

                    // The server response is a complete, paginated snapshot for this
                    // organization. Remove only cloud-mapped rows in this organization
                    // that are absent from the snapshot (for example soft-deleted rows).
                    // Legacy/local rows and rows belonging to other organizations remain untouched.
                    var staleLocalIds = new List<long>();
                    using (var findStale = c.CreateCommand())
                    {
                        findStale.Transaction = tx;
                        findStale.CommandText = @"
SELECT Id, CloudId FROM Appointments
WHERE CloudOrganizationId=@org AND CloudId IS NOT NULL";
                        findStale.Parameters.AddWithValue("@org", organizationId);
                        using (var reader = findStale.ExecuteReader())
                        {
                            while (reader.Read())
                            {
                                string cloudId = Convert.ToString(reader["CloudId"]);
                                if (!seenCloudIds.Contains(cloudId))
                                    staleLocalIds.Add(Convert.ToInt64(reader["Id"], CultureInfo.InvariantCulture));
                            }
                        }
                    }

                    foreach (long staleId in staleLocalIds)
                    {
                        using (var remove = c.CreateCommand())
                        {
                            remove.Transaction = tx;
                            remove.CommandText = "DELETE FROM Appointments WHERE Id=@id AND CloudOrganizationId=@org AND CloudId IS NOT NULL";
                            remove.Parameters.AddWithValue("@id", staleId);
                            remove.Parameters.AddWithValue("@org", organizationId);
                            remove.ExecuteNonQuery();
                        }
                    }

                    tx.Commit();
                }
            }
        }

        public static CloudAppointmentIdentity GetCloudIdentity(long localAppointmentId)
        {
            using (var c = new SQLiteConnection(ConnectionString))
            {
                c.Open();
                using (var cmd = c.CreateCommand())
                {
                    cmd.CommandText = @"
SELECT CloudId, CloudOrganizationId, CloudRowVersion
FROM Appointments WHERE Id=@id LIMIT 1";
                    cmd.Parameters.AddWithValue("@id", localAppointmentId);
                    using (var reader = cmd.ExecuteReader())
                    {
                        if (!reader.Read()) return null;
                        string cloudId = reader.IsDBNull(0) ? null : Convert.ToString(reader[0]);
                        string orgId = reader.IsDBNull(1) ? null : Convert.ToString(reader[1]);
                        long version = reader.IsDBNull(2) ? 0L : Convert.ToInt64(reader[2]);
                        if (string.IsNullOrWhiteSpace(cloudId) || string.IsNullOrWhiteSpace(orgId))
                            return null;
                        return new CloudAppointmentIdentity
                        {
                            LocalId = localAppointmentId,
                            CloudId = cloudId,
                            OrganizationId = orgId,
                            RowVersion = version
                        };
                    }
                }
            }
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
            // Quy tắc trùng lịch: bắt buộc khớp đồng thời cả mã bệnh nhân
            // và mã phiếu chỉ định. Thiếu một trong hai mã thì không kết luận trùng.
            if (string.IsNullOrWhiteSpace(patientCode)
                || string.IsNullOrWhiteSpace(examCode))
                return false;

            using (var c = new SQLiteConnection(ConnectionString))
            {
                c.Open();

                using (var cmd = c.CreateCommand())
                {
                    cmd.CommandText = @"
SELECT COUNT(*)
FROM Appointments
WHERE PatientCode = @p
AND ExamCode = @e
AND Status = 'Đã hẹn'";

                    cmd.Parameters.AddWithValue("@p", patientCode.Trim());
                    cmd.Parameters.AddWithValue("@e", examCode.Trim());

                    return Convert.ToInt32(cmd.ExecuteScalar()) > 0;
                }
            }
        }

        public static Appointment FindActiveAppointment(string patientCode, string receiptCode, string cloudOrganizationId = null)
        {
            using (var c = new SQLiteConnection(ConnectionString))
            {
                c.Open();
                using (var cmd = c.CreateCommand())
                {
                    cmd.CommandText = @"SELECT Id, PatientCode, PatientName, Department, ExamCode, ServiceName, InjectionStatus, AppointmentDate, Shift, Status, CreatedAt
FROM Appointments WHERE PatientCode=@p AND TRIM(ServiceName)=TRIM(@service) AND Status IN ('Chờ tiếp nhận','Hủy tiếp nhận')";
                    if (!string.IsNullOrWhiteSpace(cloudOrganizationId))
                        cmd.CommandText += " AND CloudOrganizationId=@cloudOrg";
                    cmd.CommandText += " ORDER BY Id DESC LIMIT 1";
                    cmd.Parameters.AddWithValue("@p", patientCode ?? "");
                    cmd.Parameters.AddWithValue("@service", receiptCode ?? "");
                    if (!string.IsNullOrWhiteSpace(cloudOrganizationId))
                        cmd.Parameters.AddWithValue("@cloudOrg", cloudOrganizationId);
                    using (var reader = cmd.ExecuteReader())
                    {
                        if (!reader.Read()) return null;
                        return new Appointment
                        {
                            Id = Convert.ToInt64(reader["Id"]),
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

        public static Appointment FindLatestAppointment(string patientCode, string receiptCode, string cloudOrganizationId = null)
        {
            using (var c = new SQLiteConnection(ConnectionString))
            {
                c.Open();
                using (var cmd = c.CreateCommand())
                {
                    cmd.CommandText = @"SELECT Id, PatientCode, PatientName, Department, ExamCode, ServiceName, InjectionStatus, AppointmentDate, Shift, Status, CreatedAt
FROM Appointments WHERE PatientCode=@p AND TRIM(ServiceName)=TRIM(@service)";
                    if (!string.IsNullOrWhiteSpace(cloudOrganizationId))
                        cmd.CommandText += " AND CloudOrganizationId=@cloudOrg";
                    cmd.CommandText += " ORDER BY Id DESC LIMIT 1";
                    cmd.Parameters.AddWithValue("@p", patientCode ?? "");
                    cmd.Parameters.AddWithValue("@service", receiptCode ?? "");
                    if (!string.IsNullOrWhiteSpace(cloudOrganizationId))
                        cmd.Parameters.AddWithValue("@cloudOrg", cloudOrganizationId);
                    using (var reader = cmd.ExecuteReader())
                    {
                        if (!reader.Read()) return null;
                        return new Appointment
                        {
                            Id = Convert.ToInt64(reader["Id"]),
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
    PatientCode, PatientName, Department,
    ExamCode, ServiceName, InjectionStatus, AppointmentDate,
    Shift, Status, CreatedAt
)
VALUES
(
    @p, @n, @department,
    @e, @s, @injection, @d,
    @h, 'Chờ tiếp nhận', @now
)";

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
            string injectionFilter,
            string cloudOrganizationId = null)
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
                    if (!string.IsNullOrWhiteSpace(cloudOrganizationId))
                    {
                        sql += " AND CloudOrganizationId = @cloudOrg";
                        cmd.Parameters.AddWithValue("@cloudOrg", cloudOrganizationId);
                    }

                    if (!string.IsNullOrWhiteSpace(shift) && shift != "Cả ngày")
                    {
                        sql += " AND TRIM(Shift) = @shift";
                        cmd.Parameters.AddWithValue("@shift", shift.Trim());
                    }

                    if (!includeReturned)
                        sql += " AND Status NOT IN ('Đã trả hẹn','Đã trả lịch')";

                    sql += @"
ORDER BY
    CASE WHEN Status = 'Hủy tiếp nhận' THEN 1 ELSE 0 END,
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
                    cmd.CommandText = @"UPDATE Appointments
SET AppointmentDate=@date, Shift=@shift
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


        /// <summary>
        /// Additive restore: keep local-only appointments, import missing appointments,
        /// and never change a returned appointment back to active. Conflicting dates
        /// for the same patient/order are reported and left untouched.
        /// </summary>
        public static MergeRestoreResult MergeDatabase(string sourcePath)
        {
            if (string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath))
                throw new FileNotFoundException("Không tìm thấy file sao lưu.", sourcePath);

            var incoming = new System.Collections.Generic.List<Appointment>();
            using (var check = new SQLiteConnection("Data Source=" + sourcePath + ";Version=3;Read Only=True;"))
            {
                check.Open();
                using (var integrity = check.CreateCommand())
                {
                    integrity.CommandText = "PRAGMA integrity_check";
                    if (!string.Equals(Convert.ToString(integrity.ExecuteScalar()), "ok", StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("File sao lưu không hợp lệ hoặc bị lỗi.");
                }

                using (var cmd = check.CreateCommand())
                {
                    cmd.CommandText = @"SELECT PatientCode, PatientName, Department, ExamCode,
ServiceName, InjectionStatus, AppointmentDate, Shift, Status, CreatedAt, ReturnedAt
FROM Appointments";
                    using (var reader = cmd.ExecuteReader())
                    {
                        while (reader.Read())
                        {
                            incoming.Add(new Appointment
                            {
                                PatientCode = Convert.ToString(reader["PatientCode"]),
                                PatientName = Convert.ToString(reader["PatientName"]),
                                Department = Convert.ToString(reader["Department"]),
                                ExamCode = Convert.ToString(reader["ExamCode"]),
                                ServiceName = Convert.ToString(reader["ServiceName"]),
                                InjectionStatus = Convert.ToString(reader["InjectionStatus"]),
                                AppointmentDate = DateTime.Parse(Convert.ToString(reader["AppointmentDate"])),
                                Shift = Convert.ToString(reader["Shift"]),
                                Status = Convert.ToString(reader["Status"]),
                                CreatedAt = DateTime.Parse(Convert.ToString(reader["CreatedAt"])),
                                ReturnedAt = reader["ReturnedAt"] == DBNull.Value ? (DateTime?)null :
                                    DateTime.Parse(Convert.ToString(reader["ReturnedAt"]))
                            });
                        }
                    }
                }
            }

            var result = new MergeRestoreResult { SourceCount = incoming.Count };
            using (var c = new SQLiteConnection(ConnectionString))
            {
                c.Open();
                using (var tx = c.BeginTransaction())
                {
                    foreach (Appointment item in incoming)
                    {
                        string patient = item.PatientCode ?? "";
                        string exam = item.ExamCode ?? "";
                        string date = item.AppointmentDate.ToString("yyyy-MM-dd");
                        string shift = (item.Shift ?? "").Trim();
                        long exactId = 0;
                        string exactStatus = "";
                        string exactReturnedAt = null;
                        bool sameOrderDifferentSchedule = false;

                        using (var find = c.CreateCommand())
                        {
                            find.Transaction = tx;
                            find.CommandText = @"SELECT Id, Status, ReturnedAt, AppointmentDate, Shift
FROM Appointments WHERE PatientCode=@p AND ExamCode=@e";
                            find.Parameters.AddWithValue("@p", patient);
                            find.Parameters.AddWithValue("@e", exam);
                            using (var reader = find.ExecuteReader())
                            {
                                while (reader.Read())
                                {
                                    string existingDate = Convert.ToString(reader["AppointmentDate"]);
                                    string existingShift = Convert.ToString(reader["Shift"]).Trim();
                                    if (string.Equals(existingDate, date, StringComparison.OrdinalIgnoreCase)
                                        && string.Equals(existingShift, shift, StringComparison.OrdinalIgnoreCase))
                                    {
                                        exactId = Convert.ToInt64(reader["Id"]);
                                        exactStatus = Convert.ToString(reader["Status"]);
                                        exactReturnedAt = reader["ReturnedAt"] == DBNull.Value ? null : Convert.ToString(reader["ReturnedAt"]);
                                        break;
                                    }
                                    sameOrderDifferentSchedule = true;
                                }
                            }
                        }

                        if (exactId > 0)
                        {
                            bool incomingReturned = IsReturnedStatus(item.Status);
                            bool localReturned = IsReturnedStatus(exactStatus);
                            if (incomingReturned && !localReturned)
                            {
                                using (var update = c.CreateCommand())
                                {
                                    update.Transaction = tx;
                                    update.CommandText = @"UPDATE Appointments
SET Status='Đã trả lịch', ReturnedAt=@returned
WHERE Id=@id AND Status='Đã hẹn'";
                                    update.Parameters.AddWithValue("@returned",
                                        (object)(item.ReturnedAt.HasValue ? item.ReturnedAt.Value.ToString("s") :
                                        (string.IsNullOrEmpty(exactReturnedAt) ? DateTime.Now.ToString("s") : exactReturnedAt)));
                                    update.Parameters.AddWithValue("@id", exactId);
                                    update.ExecuteNonQuery();
                                }
                                result.UpdatedToReturned++;
                            }
                            else
                            {
                                result.AlreadyPresent++;
                            }
                            continue;
                        }

                        if (sameOrderDifferentSchedule)
                        {
                            result.Conflicts++;
                            if (result.ConflictExamples.Count < 20)
                                result.ConflictExamples.Add(patient + " / " + exam + " | ngày trong máy hiện tại khác ngày trong bản sao lưu");
                            continue;
                        }

                        using (var add = c.CreateCommand())
                        {
                            add.Transaction = tx;
                            add.CommandText = @"INSERT INTO Appointments
(PatientCode, PatientName, Department, ExamCode, ServiceName, InjectionStatus,
 AppointmentDate, Shift, Status, CreatedAt, ReturnedAt)
VALUES(@p,@n,@department,@e,@service,@injection,@date,@shift,@status,@created,@returned)";
                            add.Parameters.AddWithValue("@p", patient);
                            add.Parameters.AddWithValue("@n", item.PatientName ?? "");
                            add.Parameters.AddWithValue("@department", item.Department ?? "");
                            add.Parameters.AddWithValue("@e", exam);
                            add.Parameters.AddWithValue("@service", item.ServiceName ?? "");
                            add.Parameters.AddWithValue("@injection", item.InjectionStatus ?? "");
                            add.Parameters.AddWithValue("@date", date);
                            add.Parameters.AddWithValue("@shift", shift);
                            add.Parameters.AddWithValue("@status", IsReturnedStatus(item.Status) ? "Đã trả lịch" : "Đã hẹn");
                            add.Parameters.AddWithValue("@created", item.CreatedAt.ToString("s"));
                            add.Parameters.AddWithValue("@returned", item.ReturnedAt.HasValue ? (object)item.ReturnedAt.Value.ToString("s") : DBNull.Value);
                            add.ExecuteNonQuery();
                        }
                        result.Added++;
                    }
                    tx.Commit();
                }
            }
            return result;
        }

        private static bool IsReturnedStatus(string status)
        {
            return string.Equals(status, "Đã trả lịch", StringComparison.OrdinalIgnoreCase)
                || string.Equals(status, "Đã trả hẹn", StringComparison.OrdinalIgnoreCase);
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

        public static void Return(long id)
        {
            using (var c = new SQLiteConnection(ConnectionString))
            {
                c.Open();

                using (var tx = c.BeginTransaction())
                using (var cmd = c.CreateCommand())
                {
                    cmd.Transaction = tx;

                    cmd.CommandText = @"
UPDATE Appointments
SET Status = 'Đã trả hẹn',
    ReturnedAt = @now
WHERE Id = @id
AND Status IN ('Chờ tiếp nhận','Hủy tiếp nhận')";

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

                    tx.Commit();
                }
            }
        }
    }
}
