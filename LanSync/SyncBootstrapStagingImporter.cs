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
        public string BackupPath { get; internal set; }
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
(SnapshotId,SchemaVersion,Watermark,GeneratedAtUtc,AppointmentCount,TombstoneCount,Sha256,ImportedAtUtc,State,StageDataSha256)
VALUES(@id,1,@watermark,@generated,@appointments,@tombstones,@sha,@imported,'Validated','')";
                        info.Parameters.AddWithValue("@id", snapshotId);
                        info.Parameters.AddWithValue("@watermark", watermark);
                        info.Parameters.AddWithValue("@generated", generatedAt.ToUniversalTime().ToString("o", CultureInfo.InvariantCulture));
                        info.Parameters.AddWithValue("@appointments", appointments.Length);
                        info.Parameters.AddWithValue("@tombstones", tombstones.Length);
                        info.Parameters.AddWithValue("@sha", sha256);
                        info.Parameters.AddWithValue("@imported", DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture));
                        info.ExecuteNonQuery();
                    }

                    string stageDataSha256 = ComputeStageDataSha256(connection, transaction, "");
                    using (var checksum = connection.CreateCommand())
                    {
                        checksum.Transaction = transaction;
                        checksum.CommandText = "UPDATE BootstrapStageInfo SET StageDataSha256=@hash WHERE SnapshotId=@id";
                        checksum.Parameters.AddWithValue("@hash", stageDataSha256);
                        checksum.Parameters.AddWithValue("@id", snapshotId);
                        if (checksum.ExecuteNonQuery() != 1)
                            throw new InvalidOperationException("Không thể lưu checksum dữ liệu staging.");
                    }

                    transaction.Commit();
                }
            }

            return new SyncBootstrapImportResult {
                SnapshotId = snapshotId, Watermark = watermark,
                AppointmentCount = appointments.Length, TombstoneCount = tombstones.Length, Sha256 = sha256
            };
        }

        /// <summary>
        /// Activates a validated snapshot only on a truly empty workstation database.
        /// Existing appointments, Outbox rows, tombstones or a prior bootstrap state cause
        /// a fail-closed refusal. The live database and staging database participate in
        /// one SQLite transaction; a failure rolls back both the imported rows and cursor.
        /// </summary>
        public SyncBootstrapImportResult Activate(string liveConnectionString, string serverKey)
        {
            if (string.IsNullOrWhiteSpace(liveConnectionString))
                throw new ArgumentException("Chuỗi kết nối database chính không được để trống.", nameof(liveConnectionString));
            if (string.IsNullOrWhiteSpace(serverKey) || serverKey.Length > 2048)
                throw new ArgumentException("ServerKey không hợp lệ.", nameof(serverKey));

            var stageBuilder = new SQLiteConnectionStringBuilder(_stagingConnectionString);
            var liveBuilder = new SQLiteConnectionStringBuilder(liveConnectionString);
            string stagePath = Path.GetFullPath(stageBuilder.DataSource);
            string livePath = Path.GetFullPath(liveBuilder.DataSource);

            // Bootstrap activation must control every handle participating in the
            // WAL-to-rollback-journal transition. Disable pooling for this activation
            // connection and clear idle handles created by earlier pooled connections.
            liveBuilder.Pooling = false;
            liveConnectionString = liveBuilder.ToString();
            SQLiteConnection.ClearAllPools();

            if (string.Equals(stagePath, livePath, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Database staging phải tách biệt database đang sử dụng.");
            if (!File.Exists(stagePath))
                throw new FileNotFoundException("Không tìm thấy database staging đã xác thực.", stagePath);

            using (var connection = new SQLiteConnection(liveConnectionString))
            {
                connection.Open();
                string backupPath = CreatePreActivationBackup(connection, livePath);

                // The online backup can leave the current SQLite handle holding
                // resources until it is closed. In WAL mode, checkpoint first, then
                // release and reopen the handle before requesting the journal transition.
                // The backup above captures the original committed WAL-mode database.
                EnsureWalCheckpointCompleted(connection);
                connection.Close();

                // System.Data.SQLite pooling can retain an idle WAL-mode handle after
                // Close(). Such pooled handles may prevent SQLite from switching the
                // database back to rollback journaling. Clear idle pooled handles before
                // reopening this activation connection. Active connections are not
                // forcibly terminated; SQLite will still reject the transition safely.
                SQLiteConnection.ClearAllPools();

                // Perform the journal-mode transition on a dedicated, non-pooled
                // connection after the backup/checkpoint handle has been closed.
                // Reusing the original handle can retain SQLite pager state even after
                // Close/Open and pool clearing.
                using (var journalConnection = new SQLiteConnection(liveConnectionString))
                {
                    journalConnection.Open();
                    SetJournalMode(journalConnection, "main", "DELETE");
                    SetSynchronousFull(journalConnection, "main");
                }

                connection.Open();

                using (var attach = connection.CreateCommand())
                {
                    attach.CommandText = "ATTACH DATABASE @path AS bootstrap_stage";
                    attach.Parameters.AddWithValue("@path", stagePath);
                    attach.ExecuteNonQuery();
                }

                try
                {
                    ConfigureAtomicAttachedTransaction(connection, stagePath);
                }
                catch
                {
                    using (var detachAfterSetupFailure = connection.CreateCommand())
                    {
                        detachAfterSetupFailure.CommandText = "DETACH DATABASE bootstrap_stage";
                        detachAfterSetupFailure.ExecuteNonQuery();
                    }
                    throw;
                }

                try
                {
                    using (var transaction = connection.BeginTransaction(IsolationLevel.Serializable))
                    {
                        string snapshotId;
                        string sha256;
                        string stageDataSha256;
                        long watermark;
                        long appointmentCount;
                        long tombstoneCount;
                        using (var info = connection.CreateCommand())
                        {
                            info.Transaction = transaction;
                            EnsureAttachedStageDataHashColumn(connection, transaction);
                            info.CommandText = @"SELECT SnapshotId,Sha256,StageDataSha256,Watermark,AppointmentCount,TombstoneCount
FROM bootstrap_stage.BootstrapStageInfo WHERE State='Validated' LIMIT 1";
                            using (var reader = info.ExecuteReader())
                            {
                                if (!reader.Read())
                                    throw new InvalidDataException("Không có snapshot staging ở trạng thái Validated.");
                                snapshotId = Convert.ToString(reader["SnapshotId"]);
                                sha256 = Convert.ToString(reader["Sha256"]);
                                stageDataSha256 = Convert.ToString(reader["StageDataSha256"]);
                                watermark = Convert.ToInt64(reader["Watermark"]);
                                appointmentCount = Convert.ToInt64(reader["AppointmentCount"]);
                                tombstoneCount = Convert.ToInt64(reader["TombstoneCount"]);
                            }
                        }

                        EnsureLiveStateTables(connection, transaction);
                        EnsureEmpty(connection, transaction, "Appointments", "Máy khách đã có lịch hẹn.");
                        EnsureEmpty(connection, transaction, "Outbox", "Máy khách còn dữ liệu Outbox.");
                        EnsureEmpty(connection, transaction, "SyncTombstones", "Máy khách đã có tombstone cục bộ.");
                        EnsureEmpty(connection, transaction, "SyncPullState", "Máy khách đã có cursor đồng bộ.");
                        EnsureEmpty(connection, transaction, "SyncBootstrapState", "Máy khách đã có trạng thái bootstrap.");

                        EnsureStageCounts(connection, transaction, appointmentCount, tombstoneCount);
                        string actualStageDataSha256 = ComputeStageDataSha256(connection, transaction, "bootstrap_stage.");
                        if (string.IsNullOrWhiteSpace(stageDataSha256) ||
                            !string.Equals(stageDataSha256, actualStageDataSha256, StringComparison.Ordinal))
                            throw new InvalidDataException("Checksum dữ liệu staging không khớp. Snapshot có thể đã bị thay đổi; cần nhập lại.");

                        using (var copyAppointments = connection.CreateCommand())
                        {
                            copyAppointments.Transaction = transaction;
                            copyAppointments.CommandText = @"INSERT INTO main.Appointments
(PatientCode,PatientName,Department,ExamCode,ServiceName,InjectionStatus,AppointmentDate,
Shift,Status,CreatedAt,ReturnedAt,SyncId,RowVersion)
SELECT PatientCode,PatientName,Department,ExamCode,ServiceName,InjectionStatus,AppointmentDate,
Shift,Status,CreatedAt,ReturnedAt,SyncId,RowVersion
FROM bootstrap_stage.BootstrapStageAppointments";
                            copyAppointments.ExecuteNonQuery();
                        }

                        using (var copyTombstones = connection.CreateCommand())
                        {
                            copyTombstones.Transaction = transaction;
                            copyTombstones.CommandText = @"INSERT INTO main.SyncTombstones
(SyncId,DeletedAtUtc,RowVersion,DeletedByClientId)
SELECT SyncId,DeletedAtUtc,RowVersion,DeletedByClientId
FROM bootstrap_stage.BootstrapStageTombstones";
                            copyTombstones.ExecuteNonQuery();
                        }

                        string now = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture);
                        using (var cursor = connection.CreateCommand())
                        {
                            cursor.Transaction = transaction;
                            cursor.CommandText = @"INSERT INTO main.SyncPullState(ServerKey,Cursor,UpdatedAtUtc)
VALUES(@server,@cursor,@at)";
                            cursor.Parameters.AddWithValue("@server", serverKey);
                            cursor.Parameters.AddWithValue("@cursor", watermark);
                            cursor.Parameters.AddWithValue("@at", now);
                            cursor.ExecuteNonQuery();
                        }

                        using (var state = connection.CreateCommand())
                        {
                            state.Transaction = transaction;
                            state.CommandText = @"INSERT INTO main.SyncBootstrapState
(ServerKey,State,SnapshotId,Watermark,Sha256,AppointmentCount,TombstoneCount,ActivatedAtUtc)
VALUES(@server,'Ready',@snapshot,@watermark,@sha,@appointments,@tombstones,@at)";
                            state.Parameters.AddWithValue("@server", serverKey);
                            state.Parameters.AddWithValue("@snapshot", snapshotId);
                            state.Parameters.AddWithValue("@watermark", watermark);
                            state.Parameters.AddWithValue("@sha", sha256);
                            state.Parameters.AddWithValue("@appointments", appointmentCount);
                            state.Parameters.AddWithValue("@tombstones", tombstoneCount);
                            state.Parameters.AddWithValue("@at", now);
                            state.ExecuteNonQuery();
                        }

                        using (var mark = connection.CreateCommand())
                        {
                            mark.Transaction = transaction;
                            mark.CommandText = "UPDATE bootstrap_stage.BootstrapStageInfo SET State='Activated' WHERE SnapshotId=@id AND State='Validated'";
                            mark.Parameters.AddWithValue("@id", snapshotId);
                            if (mark.ExecuteNonQuery() != 1)
                                throw new InvalidOperationException("Không thể đánh dấu snapshot staging đã kích hoạt.");
                        }

                        transaction.Commit();
                        return new SyncBootstrapImportResult {
                            SnapshotId = snapshotId, Watermark = watermark,
                            AppointmentCount = checked((int)appointmentCount),
                            TombstoneCount = checked((int)tombstoneCount), Sha256 = sha256,
                            BackupPath = backupPath
                        };
                    }
                }
                finally
                {
                    using (var detach = connection.CreateCommand())
                    {
                        detach.CommandText = "DETACH DATABASE bootstrap_stage";
                        detach.ExecuteNonQuery();
                    }
                }
            }
        }

        private static string CreatePreActivationBackup(SQLiteConnection liveConnection, string livePath)
        {
            string backupPath = livePath + ".prebootstrap-" + DateTime.UtcNow.ToString("yyyyMMddHHmmssfff", CultureInfo.InvariantCulture)
                + "-" + Guid.NewGuid().ToString("N") + ".bak";
            try
            {
                using (var destination = new SQLiteConnection("Data Source=" + backupPath + ";Version=3;"))
                {
                    destination.Open();
                    liveConnection.BackupDatabase(destination, "main", "main", -1, null, 0);
                }

                using (var verification = new SQLiteConnection("Data Source=" + backupPath + ";Version=3;Read Only=True;"))
                {
                    verification.Open();
                    using (var check = verification.CreateCommand())
                    {
                        check.CommandText = "PRAGMA integrity_check";
                        string result = Convert.ToString(check.ExecuteScalar());
                        if (!string.Equals(result, "ok", StringComparison.OrdinalIgnoreCase))
                            throw new InvalidDataException("Bản sao lưu trước bootstrap không vượt qua integrity_check.");
                    }
                }
                return backupPath;
            }
            catch
            {
                try { if (File.Exists(backupPath)) File.Delete(backupPath); } catch { }
                throw;
            }
        }

        private static void ConfigureAtomicAttachedTransaction(SQLiteConnection connection, string stagePath)
        {
            // SQLite's cross-database super-journal is atomic only when the main database
            // is file-backed and every participating database uses rollback journaling.
            // Refuse WAL mode rather than silently weakening crash consistency.
            // main was switched to DELETE before ATTACH; only configure the
            // attached staging database here.
            SetJournalMode(connection, "bootstrap_stage", "DELETE");
            SetSynchronousFull(connection, "bootstrap_stage");

            if (!string.Equals(ReadJournalMode(connection, "main"), "delete", StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(ReadJournalMode(connection, "bootstrap_stage"), "delete", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Không thể bật rollback journal cho cả hai database; đã dừng kích hoạt để bảo vệ tính nguyên tử.");
        }

        private static void EnsureWalCheckpointCompleted(SQLiteConnection connection)
        {
            using (var command = connection.CreateCommand())
            {
                command.CommandText = "PRAGMA main.wal_checkpoint(TRUNCATE)";
                using (var reader = command.ExecuteReader())
                {
                    if (!reader.Read())
                        throw new InvalidOperationException("Không nhận được kết quả WAL checkpoint trước bootstrap.");
                    int busy = Convert.ToInt32(reader[0]);
                    if (busy != 0)
                        throw new InvalidOperationException("Không thể hoàn tất WAL checkpoint vì database đang được sử dụng; bootstrap đã dừng an toàn.");
                }
            }
        }

        private static void SetJournalMode(SQLiteConnection connection, string schema, string mode)
        {
            using (var command = connection.CreateCommand())
            {
                command.CommandText = "PRAGMA " + schema + ".journal_mode=" + mode;
                command.ExecuteScalar();
            }
        }

        private static string ReadJournalMode(SQLiteConnection connection, string schema)
        {
            using (var command = connection.CreateCommand())
            {
                command.CommandText = "PRAGMA " + schema + ".journal_mode";
                return Convert.ToString(command.ExecuteScalar());
            }
        }

        private static void SetSynchronousFull(SQLiteConnection connection, string schema)
        {
            using (var command = connection.CreateCommand())
            {
                command.CommandText = "PRAGMA " + schema + ".synchronous=FULL";
                command.ExecuteNonQuery();
            }
        }

        private static void EnsureLiveStateTables(SQLiteConnection c, SQLiteTransaction tx)
        {
            using (var command = c.CreateCommand())
            {
                command.Transaction = tx;
                command.CommandText = @"
CREATE TABLE IF NOT EXISTS SyncPullState(
 ServerKey TEXT PRIMARY KEY, Cursor INTEGER NOT NULL DEFAULT 0, UpdatedAtUtc TEXT NOT NULL);
CREATE TABLE IF NOT EXISTS SyncBootstrapState(
 ServerKey TEXT PRIMARY KEY, State TEXT NOT NULL, SnapshotId TEXT NOT NULL,
 Watermark INTEGER NOT NULL, Sha256 TEXT NOT NULL, AppointmentCount INTEGER NOT NULL,
 TombstoneCount INTEGER NOT NULL, ActivatedAtUtc TEXT NOT NULL);";
                command.ExecuteNonQuery();
            }
        }

        private static void EnsureEmpty(SQLiteConnection c, SQLiteTransaction tx, string table, string message)
        {
            // Table names are fixed internal constants, never supplied by a remote client.
            using (var command = c.CreateCommand())
            {
                command.Transaction = tx;
                command.CommandText = "SELECT COUNT(*) FROM main." + table;
                if (Convert.ToInt64(command.ExecuteScalar()) != 0)
                    throw new InvalidOperationException(message + " Cần đối chiếu dữ liệu trước khi bootstrap.");
            }
        }

        private static void EnsureStageCounts(SQLiteConnection c, SQLiteTransaction tx,
            long appointmentCount, long tombstoneCount)
        {
            using (var command = c.CreateCommand())
            {
                command.Transaction = tx;
                command.CommandText = @"SELECT
(SELECT COUNT(*) FROM bootstrap_stage.BootstrapStageAppointments),
(SELECT COUNT(*) FROM bootstrap_stage.BootstrapStageTombstones)";
                using (var reader = command.ExecuteReader())
                {
                    if (!reader.Read()
                        || Convert.ToInt64(reader[0]) != appointmentCount
                        || Convert.ToInt64(reader[1]) != tombstoneCount)
                        throw new InvalidDataException("Dữ liệu staging thay đổi hoặc số lượng không khớp.");
                }
            }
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
 Sha256 TEXT NOT NULL, ImportedAtUtc TEXT NOT NULL, State TEXT NOT NULL,
 StageDataSha256 TEXT NOT NULL DEFAULT '');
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
            EnsureStageDataHashColumn(c, tx);
        }

        private static void EnsureStageDataHashColumn(SQLiteConnection c, SQLiteTransaction tx)
        {
            bool found = false;
            using (var command = c.CreateCommand())
            {
                command.Transaction = tx;
                command.CommandText = "PRAGMA table_info(BootstrapStageInfo)";
                using (var reader = command.ExecuteReader())
                {
                    while (reader.Read())
                    {
                        if (string.Equals(Convert.ToString(reader["name"]), "StageDataSha256", StringComparison.OrdinalIgnoreCase))
                        {
                            found = true;
                            break;
                        }
                    }
                }
            }
            if (!found)
            {
                using (var command = c.CreateCommand())
                {
                    command.Transaction = tx;
                    command.CommandText = "ALTER TABLE BootstrapStageInfo ADD COLUMN StageDataSha256 TEXT NOT NULL DEFAULT ''";
                    command.ExecuteNonQuery();
                }
            }
        }

        private static void EnsureAttachedStageDataHashColumn(SQLiteConnection c, SQLiteTransaction tx)
        {
            bool found = false;
            using (var command = c.CreateCommand())
            {
                command.Transaction = tx;
                command.CommandText = "PRAGMA bootstrap_stage.table_info(BootstrapStageInfo)";
                using (var reader = command.ExecuteReader())
                {
                    while (reader.Read())
                    {
                        if (string.Equals(Convert.ToString(reader["name"]), "StageDataSha256", StringComparison.OrdinalIgnoreCase))
                        {
                            found = true;
                            break;
                        }
                    }
                }
            }
            if (!found)
                throw new InvalidDataException("Staging được tạo bởi phiên bản cũ, chưa có checksum dữ liệu. Hãy nhập lại snapshot.");
        }

        private static string ComputeStageDataSha256(SQLiteConnection c, SQLiteTransaction tx, string prefix)
        {
            using (var stream = new MemoryStream())
            using (var writer = new BinaryWriter(stream, new UTF8Encoding(false), true))
            {
                using (var command = c.CreateCommand())
                {
                    command.Transaction = tx;
                    command.CommandText = @"SELECT SnapshotId,SchemaVersion,Watermark,GeneratedAtUtc,
AppointmentCount,TombstoneCount,Sha256 FROM " + prefix + @"BootstrapStageInfo LIMIT 1";
                    using (var reader = command.ExecuteReader())
                    {
                        if (!reader.Read()) throw new InvalidDataException("Thiếu metadata staging để tính checksum.");
                        WriteHashString(writer, Convert.ToString(reader["SnapshotId"]));
                        writer.Write(Convert.ToInt64(reader["SchemaVersion"]));
                        writer.Write(Convert.ToInt64(reader["Watermark"]));
                        WriteHashString(writer, Convert.ToString(reader["GeneratedAtUtc"]));
                        writer.Write(Convert.ToInt64(reader["AppointmentCount"]));
                        writer.Write(Convert.ToInt64(reader["TombstoneCount"]));
                        WriteHashString(writer, Convert.ToString(reader["Sha256"]));
                    }
                }

                using (var command = c.CreateCommand())
                {
                    command.Transaction = tx;
                    command.CommandText = @"SELECT SyncId,RowVersion,PatientCode,PatientName,Department,ExamCode,
ServiceName,InjectionStatus,AppointmentDate,Shift,Status,CreatedAt,ReturnedAt
FROM " + prefix + "BootstrapStageAppointments ORDER BY SyncId COLLATE BINARY";
                    using (var reader = command.ExecuteReader())
                    {
                        while (reader.Read())
                        {
                            WriteHashString(writer, Convert.ToString(reader["SyncId"]));
                            writer.Write(Convert.ToInt64(reader["RowVersion"]));
                            WriteHashString(writer, Convert.ToString(reader["PatientCode"]));
                            WriteHashString(writer, Convert.ToString(reader["PatientName"]));
                            WriteHashString(writer, Convert.ToString(reader["Department"]));
                            WriteHashString(writer, Convert.ToString(reader["ExamCode"]));
                            WriteHashString(writer, Convert.ToString(reader["ServiceName"]));
                            WriteHashString(writer, Convert.ToString(reader["InjectionStatus"]));
                            WriteHashString(writer, Convert.ToString(reader["AppointmentDate"]));
                            WriteHashString(writer, Convert.ToString(reader["Shift"]));
                            WriteHashString(writer, Convert.ToString(reader["Status"]));
                            WriteHashString(writer, Convert.ToString(reader["CreatedAt"]));
                            WriteHashNullableString(writer, reader["ReturnedAt"]);
                        }
                    }
                }

                using (var command = c.CreateCommand())
                {
                    command.Transaction = tx;
                    command.CommandText = @"SELECT SyncId,DeletedAtUtc,RowVersion,DeletedByClientId
FROM " + prefix + "BootstrapStageTombstones ORDER BY SyncId COLLATE BINARY";
                    using (var reader = command.ExecuteReader())
                    {
                        while (reader.Read())
                        {
                            WriteHashString(writer, Convert.ToString(reader["SyncId"]));
                            WriteHashString(writer, Convert.ToString(reader["DeletedAtUtc"]));
                            writer.Write(Convert.ToInt64(reader["RowVersion"]));
                            WriteHashString(writer, Convert.ToString(reader["DeletedByClientId"]));
                        }
                    }
                }

                writer.Flush();
                using (var sha = SHA256.Create())
                {
                    byte[] hash = sha.ComputeHash(stream.ToArray());
                    var hex = new StringBuilder(hash.Length * 2);
                    foreach (byte b in hash) hex.Append(b.ToString("x2", CultureInfo.InvariantCulture));
                    return hex.ToString();
                }
            }
        }

        private static void WriteHashString(BinaryWriter writer, string value)
        {
            writer.Write(value != null);
            if (value != null) writer.Write(value);
        }

        private static void WriteHashNullableString(BinaryWriter writer, object value)
        {
            if (value == null || value == DBNull.Value)
            {
                writer.Write(false);
                return;
            }
            writer.Write(true);
            writer.Write(Convert.ToString(value));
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
