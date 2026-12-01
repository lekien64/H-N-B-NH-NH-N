using System;
using System.Collections.Generic;
using System.Data;
using System.Data.SQLite;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Web.Script.Serialization;

namespace PatientAppointmentManager.LanSync
{
    public sealed class SyncBootstrapImportResult
    {
        public string SnapshotId { get; internal set; }
        public long Watermark { get; internal set; }
        public int AppointmentCount { get; internal set; }
        public int TombstoneCount { get; internal set; }
        public string Sha256 { get; internal set; }
    }

    /// <summary>
    /// Validates a complete bootstrap response and stores it in dedicated staging tables.
    /// It never changes Appointments, SyncTombstones, Outbox or SyncPullState.
    /// A separate activation procedure must be designed and approved before this data is
    /// copied into the live database.
    /// </summary>
    public sealed class SyncBootstrapStagingImporter
    {
        private const int MaximumBytes = 12 * 1024 * 1024;
        private const int MaximumRecords = 100000;
        private readonly string _stagingConnectionString;
        private readonly JavaScriptSerializer _json = new JavaScriptSerializer();

        public SyncBootstrapStagingImporter(string stagingConnectionString)
        {
            if (string.IsNullOrWhiteSpace(stagingConnectionString))
                throw new ArgumentException("Chuỗi kết nối staging không được để trống.", nameof(stagingConnectionString));
            _stagingConnectionString = stagingConnectionString;
            _json.MaxJsonLength = 16 * 1024 * 1024;
            _json.RecursionLimit = 32;
        }

        public SyncBootstrapImportResult Import(string snapshotJson)
        {
            if (string.IsNullOrWhiteSpace(snapshotJson))
                throw new InvalidDataException("Snapshot rỗng.");
            byte[] utf8 = new UTF8Encoding(false, true).GetBytes(snapshotJson);
            if (utf8.Length > MaximumBytes)
                throw new InvalidDataException("Snapshot vượt giới hạn 12 MiB.");

            Dictionary<string, object> root;
            try
            {
                root = _json.DeserializeObject(snapshotJson) as Dictionary<string, object>;
            }
            catch (Exception)
            {
                throw new InvalidDataException("Snapshot không phải JSON hợp lệ.");
            }
            if (root == null) throw new InvalidDataException("Snapshot phải là JSON object.");

            string snapshotId = RequiredString(root, "snapshotId");
            Guid parsedSnapshotId;
            if (!Guid.TryParseExact(snapshotId, "D", out parsedSnapshotId))
                throw new InvalidDataException("snapshotId không hợp lệ.");
            long schemaVersion = RequiredInt64(root, "schemaVersion", 1);
            if (schemaVersion != 1)
                throw new InvalidDataException("Phiên bản schema snapshot không được hỗ trợ.");
            long watermark = RequiredInt64(root, "watermark", 0);
            DateTime generatedAt;
            if (!DateTime.TryParse(RequiredString(root, "generatedAtUtc"), CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind, out generatedAt))
                throw new InvalidDataException("generatedAtUtc không hợp lệ.");

            object[] appointments = RequiredArray(root, "appointments");
            object[] tombstones = RequiredArray(root, "tombstones");
            long appointmentCount = RequiredInt64(root, "appointmentCount", 0);
            long tombstoneCount = RequiredInt64(root, "tombstoneCount", 0);
            if (appointmentCount != appointments.Length || tombstoneCount != tombstones.Length)
                throw new InvalidDataException("Số lượng bản ghi không khớp snapshot.");
            if (appointments.Length > MaximumRecords || tombstones.Length > MaximumRecords)
                throw new InvalidDataException("Snapshot vượt giới hạn số bản ghi.");

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var validatedAppointments = new List<Dictionary<string, object>>(appointments.Length);
            foreach (object value in appointments)
            {
                var row = value as Dictionary<string, object>;
                if (row == null) throw new InvalidDataException("Appointment phải là JSON object.");
                string syncId = RequiredGuid(row, "SyncId");
                if (!seen.Add(syncId)) throw new InvalidDataException("Snapshot có SyncId lịch bị trùng.");
                RequiredInt64(row, "RowVersion", 1);
                RequiredString(row, "PatientCode");
                RequiredString(row, "PatientName");
                RequiredStringAllowEmpty(row, "Department");
                RequiredString(row, "ExamCode");
                RequiredString(row, "ServiceName");
                RequiredString(row, "InjectionStatus");
                RequiredString(row, "AppointmentDate");
                RequiredString(row, "Shift");
                RequiredString(row, "Status");
                RequiredString(row, "CreatedAt");
                OptionalString(row, "ReturnedAt");
                validatedAppointments.Add(row);
            }

            var validatedTombstones = new List<Dictionary<string, object>>(tombstones.Length);
            foreach (object value in tombstones)
            {
                var row = value as Dictionary<string, object>;
                if (row == null) throw new InvalidDataException("Tombstone phải là JSON object.");
                string syncId = RequiredGuid(row, "SyncId");
                if (!seen.Add(syncId))
                    throw new InvalidDataException("SyncId xuất hiện đồng thời trong lịch và tombstone hoặc bị trùng.");
                RequiredString(row, "DeletedAtUtc");
                RequiredInt64(row, "RowVersion", 1);
                RequiredString(row, "DeletedByClientId");
                validatedTombstones.Add(row);
            }

            string sha256;
            using (var sha = SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(utf8);
                var hex = new StringBuilder(hash.Length * 2);
                foreach (byte b in hash) hex.Append(b.ToString("x2", CultureInfo.InvariantCulture));
                sha256 = hex.ToString();
            }

            using (var connection = new SQLiteConnection(_stagingConnectionString))
            {
                connection.Open();
                using (var transaction = connection.BeginTransaction(IsolationLevel.Serializable))
                {
                    CreateStageSchema(connection, transaction);
                    using (var clear = connection.CreateCommand())
                    {
                        clear.Transaction = transaction;
                        clear.CommandText = "DELETE FROM BootstrapStageAppointments; DELETE FROM BootstrapStageTombstones; DELETE FROM BootstrapStageInfo;";
                        clear.ExecuteNonQuery();
                    }

                    foreach (var row in validatedAppointments)
                        InsertAppointment(connection, transaction, row);
                    foreach (var row in validatedTombstones)
                        InsertTombstone(connection, transaction, row);

                    using (var info = connection.CreateCommand())
                    {
                        info.Transaction = transaction;
                        info.CommandText = @"INSERT INTO BootstrapStageInfo
(SnapshotId,SchemaVersion,Watermark,GeneratedAtUtc,AppointmentCount,TombstoneCount,Sha256,ImportedAtUtc,State)
VALUES(@id,1,@watermark,@generated,@appointments,@tombstones,@sha,@imported,'Validated')";
                        info.Parameters.AddWithValue("@id", snapshotId);
                        info.Parameters.AddWithValue("@watermark", watermark);
                        info.Parameters.AddWithValue("@generated", generatedAt.ToUniversalTime().ToString("o", CultureInfo.InvariantCulture));
                        info.Parameters.AddWithValue("@appointments", appointments.Length);
                        info.Parameters.AddWithValue("@tombstones", tombstones.Length);
                        info.Parameters.AddWithValue("@sha", sha256);
                        info.Parameters.AddWithValue("@imported", DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture));
                        info.ExecuteNonQuery();
                    }

                    transaction.Commit();
                }
            }

            return new SyncBootstrapImportResult {
                SnapshotId = snapshotId, Watermark = watermark,
                AppointmentCount = appointments.Length, TombstoneCount = tombstones.Length, Sha256 = sha256
            };
        }

        private static void CreateStageSchema(SQLiteConnection c, SQLiteTransaction tx)
        {
            using (var cmd = c.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = @"
CREATE TABLE IF NOT EXISTS BootstrapStageInfo(
 SnapshotId TEXT PRIMARY KEY, SchemaVersion INTEGER NOT NULL, Watermark INTEGER NOT NULL,
 GeneratedAtUtc TEXT NOT NULL, AppointmentCount INTEGER NOT NULL, TombstoneCount INTEGER NOT NULL,
 Sha256 TEXT NOT NULL, ImportedAtUtc TEXT NOT NULL, State TEXT NOT NULL);
CREATE TABLE IF NOT EXISTS BootstrapStageAppointments(
 SyncId TEXT PRIMARY KEY, RowVersion INTEGER NOT NULL, PatientCode TEXT NOT NULL,
 PatientName TEXT NOT NULL, Department TEXT NOT NULL, ExamCode TEXT NOT NULL,
 ServiceName TEXT NOT NULL, InjectionStatus TEXT NOT NULL, AppointmentDate TEXT NOT NULL,
 Shift TEXT NOT NULL, Status TEXT NOT NULL, CreatedAt TEXT NOT NULL, ReturnedAt TEXT NULL);
CREATE TABLE IF NOT EXISTS BootstrapStageTombstones(
 SyncId TEXT PRIMARY KEY, DeletedAtUtc TEXT NOT NULL, RowVersion INTEGER NOT NULL,
 DeletedByClientId TEXT NOT NULL);";
                cmd.ExecuteNonQuery();
            }
        }

        private static void InsertAppointment(SQLiteConnection c, SQLiteTransaction tx, IDictionary<string, object> row)
        {
            using (var cmd = c.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = @"INSERT INTO BootstrapStageAppointments
(SyncId,RowVersion,PatientCode,PatientName,Department,ExamCode,ServiceName,InjectionStatus,
AppointmentDate,Shift,Status,CreatedAt,ReturnedAt)
VALUES(@id,@version,@patient,@name,@department,@exam,@service,@injection,@date,@shift,@status,@created,@returned)";
                Add(cmd, "@id", row, "SyncId"); Add(cmd, "@version", row, "RowVersion");
                Add(cmd, "@patient", row, "PatientCode"); Add(cmd, "@name", row, "PatientName");
                Add(cmd, "@department", row, "Department"); Add(cmd, "@exam", row, "ExamCode");
                Add(cmd, "@service", row, "ServiceName"); Add(cmd, "@injection", row, "InjectionStatus");
                Add(cmd, "@date", row, "AppointmentDate"); Add(cmd, "@shift", row, "Shift");
                Add(cmd, "@status", row, "Status"); Add(cmd, "@created", row, "CreatedAt");
                Add(cmd, "@returned", row, "ReturnedAt");
                cmd.ExecuteNonQuery();
            }
        }

        private static void InsertTombstone(SQLiteConnection c, SQLiteTransaction tx, IDictionary<string, object> row)
        {
            using (var cmd = c.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = @"INSERT INTO BootstrapStageTombstones
(SyncId,DeletedAtUtc,RowVersion,DeletedByClientId) VALUES(@id,@deleted,@version,@client)";
                Add(cmd, "@id", row, "SyncId"); Add(cmd, "@deleted", row, "DeletedAtUtc");
                Add(cmd, "@version", row, "RowVersion"); Add(cmd, "@client", row, "DeletedByClientId");
                cmd.ExecuteNonQuery();
            }
        }

        private static void Add(SQLiteCommand cmd, string parameter, IDictionary<string, object> row, string key)
        {
            object value;
            cmd.Parameters.AddWithValue(parameter,
                row.TryGetValue(key, out value) && value != null ? value : DBNull.Value);
        }

        private static object[] RequiredArray(IDictionary<string, object> row, string key)
        {
            object value;
            object[] array;
            if (!row.TryGetValue(key, out value) || (array = value as object[]) == null)
                throw new InvalidDataException("Thiếu mảng " + key + ".");
            return array;
        }

        private static string RequiredGuid(IDictionary<string, object> row, string key)
        {
            string value = RequiredString(row, key);
            Guid parsed;
            if (!Guid.TryParseExact(value, "D", out parsed))
                throw new InvalidDataException(key + " phải là GUID dạng D.");
            return value;
        }

        private static string RequiredString(IDictionary<string, object> row, string key)
        {
            string value = RequiredStringAllowEmpty(row, key);
            if (string.IsNullOrWhiteSpace(value)) throw new InvalidDataException("Trường " + key + " rỗng.");
            return value;
        }

        private static string RequiredStringAllowEmpty(IDictionary<string, object> row, string key)
        {
            object value;
            if (!row.TryGetValue(key, out value) || !(value is string))
                throw new InvalidDataException("Trường " + key + " không hợp lệ.");
            return (string)value;
        }

        private static string OptionalString(IDictionary<string, object> row, string key)
        {
            object value;
            if (!row.TryGetValue(key, out value) || value == null) return null;
            if (!(value is string)) throw new InvalidDataException("Trường " + key + " không hợp lệ.");
            return (string)value;
        }

        private static long RequiredInt64(IDictionary<string, object> row, string key, long minimum)
        {
            object value;
            long result;
            if (!row.TryGetValue(key, out value) || value == null ||
                !long.TryParse(Convert.ToString(value, CultureInfo.InvariantCulture),
                    NumberStyles.Integer, CultureInfo.InvariantCulture, out result) || result < minimum)
                throw new InvalidDataException("Trường " + key + " không hợp lệ.");
            return result;
        }
    }
}
