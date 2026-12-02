using System;
using System.Data.SQLite;
using System.IO;
using System.Web.Script.Serialization;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using PatientAppointmentManager.LanSync;

namespace PatientAppointmentManager.Tests
{
    [TestClass]
    public class SyncBootstrapStagingImporterTests
    {
        private string _path;
        private string _connectionString;
        private string _livePath;
        private string _liveConnectionString;
        private string _backupPath;
        private string _recoveryPath;

        [TestInitialize]
        public void SetUp()
        {
            _path = Path.Combine(Path.GetTempPath(), "sohen-bootstrap-stage-" + Guid.NewGuid().ToString("N") + ".db");
            _connectionString = "Data Source=" + _path + ";Version=3;";
            _livePath = Path.Combine(Path.GetTempPath(), "sohen-bootstrap-live-" + Guid.NewGuid().ToString("N") + ".db");
            _liveConnectionString = "Data Source=" + _livePath + ";Version=3;";
        }

        [TestCleanup]
        public void TearDown()
        {
            SQLiteConnection.ClearAllPools();
            try { if (File.Exists(_path)) File.Delete(_path); } catch { }
            try { if (File.Exists(_livePath)) File.Delete(_livePath); } catch { }
            try { if (!string.IsNullOrEmpty(_recoveryPath) && File.Exists(_recoveryPath)) File.Delete(_recoveryPath); } catch { }
            try
            {
                foreach (string file in Directory.GetFiles(Path.GetDirectoryName(_livePath), Path.GetFileName(_livePath) + ".prebootstrap-*.bak"))
                    File.Delete(file);
            }
            catch { }
        }

        [TestMethod]
        public void Import_ValidSnapshotStoresRowsAndWatermarkOnlyInStage()
        {
            string appointmentId = Guid.NewGuid().ToString("D");
            string tombstoneId = Guid.NewGuid().ToString("D");
            var importer = new SyncBootstrapStagingImporter(_connectionString);

            SyncBootstrapImportResult result = importer.Import(Snapshot(7, appointmentId, tombstoneId));

            Assert.AreEqual(7L, result.Watermark);
            Assert.AreEqual(1, result.AppointmentCount);
            Assert.AreEqual(1, result.TombstoneCount);
            Assert.AreEqual(64, result.Sha256.Length);
            Assert.AreEqual(1L, Scalar("SELECT COUNT(*) FROM BootstrapStageAppointments"));
            Assert.AreEqual(1L, Scalar("SELECT COUNT(*) FROM BootstrapStageTombstones"));
            Assert.AreEqual(7L, Scalar("SELECT Watermark FROM BootstrapStageInfo"));
            Assert.AreEqual("Validated", Text("SELECT State FROM BootstrapStageInfo"));
            Assert.AreEqual(0L, Scalar("SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='Appointments'"));
            Assert.AreEqual(0L, Scalar("SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='SyncPullState'"));
        }

        [TestMethod]
        public void Import_InvalidCountDoesNotReplacePreviouslyValidatedStage()
        {
            string appointmentId = Guid.NewGuid().ToString("D");
            string tombstoneId = Guid.NewGuid().ToString("D");
            var importer = new SyncBootstrapStagingImporter(_connectionString);
            importer.Import(Snapshot(7, appointmentId, tombstoneId));

            string invalid = Snapshot(8, Guid.NewGuid().ToString("D"), Guid.NewGuid().ToString("D"))
                .Replace("\"appointmentCount\":1", "\"appointmentCount\":2");
            Assert.ThrowsException<InvalidDataException>(() => importer.Import(invalid));

            Assert.AreEqual(7L, Scalar("SELECT Watermark FROM BootstrapStageInfo"));
            Assert.AreEqual(appointmentId, Text("SELECT SyncId FROM BootstrapStageAppointments"));
        }

        [TestMethod]
        public void Import_RejectsDuplicateSyncIdsAcrossAppointmentsAndTombstones()
        {
            string id = Guid.NewGuid().ToString("D");
            string snapshot = Snapshot(1, id, id);
            Assert.ThrowsException<InvalidDataException>(() =>
                new SyncBootstrapStagingImporter(_connectionString).Import(snapshot));
            Assert.AreEqual(0L, Scalar("SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='BootstrapStageInfo'"));
        }

        [TestMethod]
        public void Activate_EmptyWorkstationCopiesSnapshotAndSetsReadyCursorAtomically()
        {
            string appointmentId = Guid.NewGuid().ToString("D");
            string tombstoneId = Guid.NewGuid().ToString("D");
            var importer = new SyncBootstrapStagingImporter(_connectionString);
            importer.Import(Snapshot(12, appointmentId, tombstoneId));
            CreateEmptyLiveDatabase();

            SyncBootstrapImportResult result = importer.Activate(_liveConnectionString, "https://server.example/api/v1/");

            Assert.AreEqual(12L, result.Watermark);
            Assert.IsFalse(string.IsNullOrWhiteSpace(result.BackupPath));
            Assert.IsTrue(File.Exists(result.BackupPath));
            _backupPath = result.BackupPath;
            using (var backup = new SQLiteConnection("Data Source=" + result.BackupPath + ";Version=3;Read Only=True;"))
            {
                backup.Open();
                using (var check = backup.CreateCommand())
                {
                    check.CommandText = "PRAGMA integrity_check";
                    Assert.AreEqual("ok", Convert.ToString(check.ExecuteScalar()));
                }
                using (var count = backup.CreateCommand())
                {
                    count.CommandText = "SELECT COUNT(*) FROM Appointments";
                    Assert.AreEqual(0L, Convert.ToInt64(count.ExecuteScalar()));
                }
            }
            Assert.AreEqual("delete", LiveText("PRAGMA journal_mode").ToLowerInvariant());
            Assert.AreEqual("delete", Text("PRAGMA journal_mode").ToLowerInvariant());
            Assert.AreEqual(1L, LiveScalar("SELECT COUNT(*) FROM Appointments"));
            Assert.AreEqual(1L, LiveScalar("SELECT COUNT(*) FROM SyncTombstones"));
            Assert.AreEqual(12L, LiveScalar("SELECT Cursor FROM SyncPullState"));
            Assert.AreEqual("Ready", LiveText("SELECT State FROM SyncBootstrapState"));
            Assert.AreEqual("Activated", Text("SELECT State FROM BootstrapStageInfo"));
            Assert.AreEqual(0L, LiveScalar("SELECT COUNT(*) FROM Outbox"));
        }

        [TestMethod]
        public void Activate_BackupCanBeRestoredToSeparateDatabaseBeforeBootstrapState()
        {
            var importer = new SyncBootstrapStagingImporter(_connectionString);
            importer.Import(Snapshot(12, Guid.NewGuid().ToString("D"), Guid.NewGuid().ToString("D")));
            CreateEmptyLiveDatabase();

            using (var connection = new SQLiteConnection(_liveConnectionString))
            using (var command = connection.CreateCommand())
            {
                connection.Open();
                command.CommandText = @"
CREATE TABLE RecoveryMarker(Value TEXT NOT NULL);
INSERT INTO RecoveryMarker(Value) VALUES('PRE_BOOTSTRAP_STATE');";
                command.ExecuteNonQuery();
            }

            SyncBootstrapImportResult result = importer.Activate(
                _liveConnectionString, "https://server.example/api/v1/");
            Assert.IsTrue(File.Exists(result.BackupPath));

            _recoveryPath = Path.Combine(Path.GetTempPath(),
                "sohen-bootstrap-recovery-" + Guid.NewGuid().ToString("N") + ".db");
            using (var backup = new SQLiteConnection(
                "Data Source=" + result.BackupPath + ";Version=3;Read Only=True;"))
            using (var restored = new SQLiteConnection(
                "Data Source=" + _recoveryPath + ";Version=3;"))
            {
                backup.Open();
                restored.Open();
                backup.BackupDatabase(restored, "main", "main", -1, null, 0);
            }

            using (var restored = new SQLiteConnection(
                "Data Source=" + _recoveryPath + ";Version=3;Read Only=True;"))
            {
                restored.Open();
                using (var integrity = restored.CreateCommand())
                {
                    integrity.CommandText = "PRAGMA integrity_check";
                    Assert.AreEqual("ok", Convert.ToString(integrity.ExecuteScalar()));
                }
                using (var marker = restored.CreateCommand())
                {
                    marker.CommandText = "SELECT Value FROM RecoveryMarker";
                    Assert.AreEqual("PRE_BOOTSTRAP_STATE", Convert.ToString(marker.ExecuteScalar()));
                }
                using (var appointments = restored.CreateCommand())
                {
                    appointments.CommandText = "SELECT COUNT(*) FROM Appointments";
                    Assert.AreEqual(0L, Convert.ToInt64(appointments.ExecuteScalar()));
                }
            }

            Assert.AreEqual(1L, LiveScalar("SELECT COUNT(*) FROM Appointments"));
            Assert.AreEqual("Ready", LiveText("SELECT State FROM SyncBootstrapState"));
        }

        [TestMethod]
        public void Activate_PreservesWalModeAndCreatesVerifiedBackup()
        {
            var importer = new SyncBootstrapStagingImporter(_connectionString);
            importer.Import(Snapshot(12, Guid.NewGuid().ToString("D"), Guid.NewGuid().ToString("D")));
            CreateEmptyLiveDatabase();
            using (var connection = new SQLiteConnection(_liveConnectionString))
            using (var command = connection.CreateCommand())
            {
                connection.Open();
                command.CommandText = @"PRAGMA journal_mode=WAL;
CREATE TABLE WalModeBackupMarker(Value TEXT NOT NULL);
INSERT INTO WalModeBackupMarker(Value) VALUES('COMMITTED_BEFORE_BOOTSTRAP');";
                command.ExecuteNonQuery();
                Assert.AreEqual("wal", Convert.ToString(new SQLiteCommand("PRAGMA journal_mode", connection).ExecuteScalar()).ToLowerInvariant());
            }

            SyncBootstrapImportResult result = importer.Activate(_liveConnectionString, "https://server.example/api/v1/");
            Assert.AreEqual("wal", LiveText("PRAGMA journal_mode").ToLowerInvariant());
            Assert.IsTrue(File.Exists(result.BackupPath));
            using (var backup = new SQLiteConnection("Data Source=" + result.BackupPath + ";Version=3;Read Only=True;"))
            using (var marker = backup.CreateCommand())
            {
                backup.Open();
                marker.CommandText = "SELECT Value FROM WalModeBackupMarker";
                Assert.AreEqual("COMMITTED_BEFORE_BOOTSTRAP", Convert.ToString(marker.ExecuteScalar()));
            }
        }

        [TestMethod]
        public void Activate_RetryAfterLiveCommitBeforeStageMarkIsIdempotent()
        {
            var importer = new SyncBootstrapStagingImporter(_connectionString);
            importer.Import(Snapshot(19, Guid.NewGuid().ToString("D"), Guid.NewGuid().ToString("D")));
            CreateEmptyLiveDatabase();

            SyncBootstrapImportResult first = importer.Activate(_liveConnectionString, "https://server.example/api/v1/");
            Assert.IsTrue(File.Exists(first.BackupPath));

            // Simulate process termination after the live transaction committed but before
            // the separate staging marker transaction completed.
            using (var stage = new SQLiteConnection(_connectionString))
            using (var command = stage.CreateCommand())
            {
                stage.Open();
                command.CommandText = "UPDATE BootstrapStageInfo SET State='Validated' WHERE SnapshotId=@id";
                command.Parameters.AddWithValue("@id", first.SnapshotId);
                Assert.AreEqual(1, command.ExecuteNonQuery());
            }

            SyncBootstrapImportResult retry = importer.Activate(_liveConnectionString, "https://server.example/api/v1/");
            Assert.AreEqual(first.SnapshotId, retry.SnapshotId);
            Assert.AreEqual(1L, LiveScalar("SELECT COUNT(*) FROM Appointments"));
            Assert.AreEqual(1L, LiveScalar("SELECT COUNT(*) FROM SyncTombstones"));
            Assert.AreEqual(19L, LiveScalar("SELECT Cursor FROM SyncPullState WHERE ServerKey='https://server.example/api/v1/'"));
            Assert.AreEqual("Ready", LiveText("SELECT State FROM SyncBootstrapState WHERE ServerKey='https://server.example/api/v1/'"));
            Assert.AreEqual("Activated", Text("SELECT State FROM BootstrapStageInfo WHERE SnapshotId='" + first.SnapshotId + "'"));
        }

        [TestMethod]
        public void Activate_RejectsMismatchedExistingReadyStateWithoutOverwriting()
        {
            var importer = new SyncBootstrapStagingImporter(_connectionString);
            importer.Import(Snapshot(23, Guid.NewGuid().ToString("D"), Guid.NewGuid().ToString("D")));
            CreateEmptyLiveDatabase();

            const string serverKey = "https://server.example/api/v1/";
            using (var live = new SQLiteConnection(_liveConnectionString))
            using (var command = live.CreateCommand())
            {
                live.Open();
                command.CommandText = @"
CREATE TABLE SyncBootstrapState(
 ServerKey TEXT PRIMARY KEY, State TEXT NOT NULL, SnapshotId TEXT NOT NULL,
 Watermark INTEGER NOT NULL, Sha256 TEXT NOT NULL, AppointmentCount INTEGER NOT NULL,
 TombstoneCount INTEGER NOT NULL, ActivatedAtUtc TEXT NOT NULL);
INSERT INTO SyncBootstrapState
(ServerKey,State,SnapshotId,Watermark,Sha256,AppointmentCount,TombstoneCount,ActivatedAtUtc)
VALUES('https://server.example/api/v1/','Ready','00000000-0000-0000-0000-000000000001',
99,'different-checksum',0,0,'2026-12-02T00:00:00Z');";
                command.ExecuteNonQuery();
            }

            Assert.ThrowsException<InvalidOperationException>(() =>
                importer.Activate(_liveConnectionString, serverKey));

            Assert.AreEqual(0L, LiveScalar("SELECT COUNT(*) FROM Appointments"));
            Assert.AreEqual(0L, LiveScalar("SELECT COUNT(*) FROM SyncTombstones"));
            Assert.AreEqual(99L, LiveScalar("SELECT Watermark FROM SyncBootstrapState WHERE ServerKey='" + serverKey + "'"));
            Assert.AreEqual("Validated", Text("SELECT State FROM BootstrapStageInfo"));
        }

        [TestMethod]
        public void Activate_RollsBackPartialCopyWhenTombstoneInsertFails()
        {
            var importer = new SyncBootstrapStagingImporter(_connectionString);
            importer.Import(Snapshot(12, Guid.NewGuid().ToString("D"), Guid.NewGuid().ToString("D")));
            CreateEmptyLiveDatabase();

            // Force the second copy phase to fail after the appointment INSERT has run.
            using (var connection = new SQLiteConnection(_liveConnectionString))
            using (var command = connection.CreateCommand())
            {
                connection.Open();
                command.CommandText = @"
DROP TABLE SyncTombstones;
CREATE TABLE SyncTombstones(
 SyncId TEXT PRIMARY KEY, DeletedAtUtc TEXT NOT NULL, RowVersion INTEGER NOT NULL,
 DeletedByClientId TEXT NOT NULL CHECK(0));";
                command.ExecuteNonQuery();
            }

            Assert.ThrowsException<SQLiteException>(() =>
                importer.Activate(_liveConnectionString, "https://server.example/api/v1/"));

            // Fresh connections must see no partial copy or cursor; staging stays retryable.
            Assert.AreEqual(0L, LiveScalar("SELECT COUNT(*) FROM Appointments"));
            Assert.AreEqual(0L, LiveScalar("SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='SyncPullState'"));
            Assert.AreEqual(0L, LiveScalar("SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='SyncBootstrapState'"));
            Assert.AreEqual("Validated", Text("SELECT State FROM BootstrapStageInfo"));

            string[] backups = Directory.GetFiles(Path.GetDirectoryName(_livePath),
                Path.GetFileName(_livePath) + ".prebootstrap-*.bak");
            Assert.AreEqual(1, backups.Length);
            using (var backup = new SQLiteConnection("Data Source=" + backups[0] + ";Version=3;Read Only=True;"))
            using (var check = backup.CreateCommand())
            {
                backup.Open();
                check.CommandText = "PRAGMA integrity_check";
                Assert.AreEqual("ok", Convert.ToString(check.ExecuteScalar()));
            }

            // Repair the deliberately broken destination constraint and retry using
            // the same validated snapshot. The failed attempt must not poison staging.
            using (var connection = new SQLiteConnection(_liveConnectionString))
            using (var command = connection.CreateCommand())
            {
                connection.Open();
                command.CommandText = @"
DROP TABLE SyncTombstones;
CREATE TABLE SyncTombstones(
 SyncId TEXT PRIMARY KEY, DeletedAtUtc TEXT NOT NULL, RowVersion INTEGER NOT NULL,
 DeletedByClientId TEXT NOT NULL);";
                command.ExecuteNonQuery();
            }

            SyncBootstrapImportResult retry = importer.Activate(
                _liveConnectionString, "https://server.example/api/v1/");

            Assert.AreEqual(1L, LiveScalar("SELECT COUNT(*) FROM Appointments"));
            Assert.AreEqual(1L, LiveScalar("SELECT COUNT(*) FROM SyncTombstones"));
            Assert.AreEqual(12L, LiveScalar("SELECT Cursor FROM SyncPullState"));
            Assert.AreEqual("Ready", LiveText("SELECT State FROM SyncBootstrapState"));
            Assert.AreEqual("Activated", Text("SELECT State FROM BootstrapStageInfo"));
            Assert.IsTrue(File.Exists(retry.BackupPath));
        }

        [TestMethod]
        public void Activate_RejectsAppointmentTamperingAndLeavesLiveDatabaseUntouched()
        {
            var importer = new SyncBootstrapStagingImporter(_connectionString);
            importer.Import(Snapshot(12, Guid.NewGuid().ToString("D"), Guid.NewGuid().ToString("D")));
            CreateEmptyLiveDatabase();
            ExecuteStage("UPDATE BootstrapStageAppointments SET PatientName='TAMPERED'");

            Assert.ThrowsException<InvalidDataException>(() =>
                importer.Activate(_liveConnectionString, "https://server.example/api/v1/"));

            Assert.AreEqual(0L, LiveScalar("SELECT COUNT(*) FROM Appointments"));
            Assert.AreEqual("Validated", Text("SELECT State FROM BootstrapStageInfo"));
        }

        [TestMethod]
        public void Activate_RejectsTombstoneTamperingAndLeavesLiveDatabaseUntouched()
        {
            var importer = new SyncBootstrapStagingImporter(_connectionString);
            importer.Import(Snapshot(12, Guid.NewGuid().ToString("D"), Guid.NewGuid().ToString("D")));
            CreateEmptyLiveDatabase();
            ExecuteStage("UPDATE BootstrapStageTombstones SET DeletedByClientId='TAMPERED'");

            Assert.ThrowsException<InvalidDataException>(() =>
                importer.Activate(_liveConnectionString, "https://server.example/api/v1/"));

            Assert.AreEqual(0L, LiveScalar("SELECT COUNT(*) FROM Appointments"));
            Assert.AreEqual("Validated", Text("SELECT State FROM BootstrapStageInfo"));
        }

        [TestMethod]
        public void Activate_RejectsChecksumMetadataTampering()
        {
            var importer = new SyncBootstrapStagingImporter(_connectionString);
            importer.Import(Snapshot(12, Guid.NewGuid().ToString("D"), Guid.NewGuid().ToString("D")));
            CreateEmptyLiveDatabase();
            ExecuteStage("UPDATE BootstrapStageInfo SET StageDataSha256=lower(hex(randomblob(32)))");

            Assert.ThrowsException<InvalidDataException>(() =>
                importer.Activate(_liveConnectionString, "https://server.example/api/v1/"));

            Assert.AreEqual(0L, LiveScalar("SELECT COUNT(*) FROM Appointments"));
        }

        [TestMethod]
        public void Activate_RefusesWorkstationWithExistingAppointmentsAndPreservesThem()
        {
            string appointmentId = Guid.NewGuid().ToString("D");
            var importer = new SyncBootstrapStagingImporter(_connectionString);
            importer.Import(Snapshot(12, appointmentId, Guid.NewGuid().ToString("D")));
            CreateEmptyLiveDatabase();
            using (var connection = new SQLiteConnection(_liveConnectionString))
            using (var command = connection.CreateCommand())
            {
                connection.Open();
                command.CommandText = @"INSERT INTO Appointments
(PatientCode,PatientName,Department,ExamCode,ServiceName,InjectionStatus,AppointmentDate,
Shift,Status,CreatedAt,SyncId,RowVersion)
VALUES('LOCAL','LOCAL TEST','','CT','CT','No','2026-12-01','AM','Booked',
'2026-12-01T08:00:00',@id,1)";
                command.Parameters.AddWithValue("@id", Guid.NewGuid().ToString("D"));
                command.ExecuteNonQuery();
            }

            Assert.ThrowsException<InvalidOperationException>(() =>
                importer.Activate(_liveConnectionString, "https://server.example/api/v1/"));

            Assert.AreEqual(1L, LiveScalar("SELECT COUNT(*) FROM Appointments"));
            // Activation must roll back schema creation as well as copied data when
            // the workstation is not empty. These tables must remain absent.
            Assert.AreEqual(0L, LiveScalar("SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='SyncPullState'"));
            Assert.AreEqual(0L, LiveScalar("SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='SyncBootstrapState'"));
            Assert.AreEqual("Validated", Text("SELECT State FROM BootstrapStageInfo"));
        }

        private void ExecuteStage(string sql)
        {
            using (var connection = new SQLiteConnection(_connectionString))
            using (var command = connection.CreateCommand())
            {
                connection.Open();
                command.CommandText = sql;
                command.ExecuteNonQuery();
            }
        }

        private void CreateEmptyLiveDatabase()
        {
            using (var connection = new SQLiteConnection(_liveConnectionString))
            using (var command = connection.CreateCommand())
            {
                connection.Open();
                command.CommandText = @"
CREATE TABLE Appointments(
 Id INTEGER PRIMARY KEY AUTOINCREMENT, PatientCode TEXT NOT NULL, PatientName TEXT NOT NULL,
 Department TEXT NOT NULL DEFAULT '', ExamCode TEXT NOT NULL DEFAULT '', ServiceName TEXT NOT NULL DEFAULT '',
 InjectionStatus TEXT NOT NULL DEFAULT '', AppointmentDate TEXT NOT NULL, Shift TEXT NOT NULL,
 Status TEXT NOT NULL, CreatedAt TEXT NOT NULL, ReturnedAt TEXT NULL, SyncId TEXT NOT NULL UNIQUE,
 RowVersion INTEGER NOT NULL DEFAULT 1);
CREATE TABLE Outbox(Sequence INTEGER PRIMARY KEY, State INTEGER NOT NULL DEFAULT 0);
CREATE TABLE SyncTombstones(
 SyncId TEXT PRIMARY KEY, DeletedAtUtc TEXT NOT NULL, RowVersion INTEGER NOT NULL, DeletedByClientId TEXT NOT NULL);
CREATE TABLE AuditLog(Id INTEGER PRIMARY KEY, AppointmentId INTEGER NOT NULL, Action TEXT NOT NULL);";
                command.ExecuteNonQuery();
            }
        }

        private long LiveScalar(string sql)
        {
            using (var connection = new SQLiteConnection(_liveConnectionString))
            using (var command = connection.CreateCommand())
            {
                connection.Open();
                command.CommandText = sql;
                return Convert.ToInt64(command.ExecuteScalar());
            }
        }

        private string LiveText(string sql)
        {
            using (var connection = new SQLiteConnection(_liveConnectionString))
            using (var command = connection.CreateCommand())
            {
                connection.Open();
                command.CommandText = sql;
                return Convert.ToString(command.ExecuteScalar());
            }
        }

        private string Snapshot(long watermark, string appointmentId, string tombstoneId)
        {
            return new JavaScriptSerializer().Serialize(new {
                snapshotId = Guid.NewGuid().ToString("D"),
                schemaVersion = 1,
                watermark = watermark,
                generatedAtUtc = DateTime.UtcNow.ToString("o"),
                appointmentCount = 1,
                tombstoneCount = 1,
                appointments = new[] { new {
                    SyncId = appointmentId, RowVersion = 2L, PatientCode = "TEST001",
                    PatientName = "BENH NHAN GIA", Department = "", ExamCode = "CT001",
                    ServiceName = "CHUP CLVT", InjectionStatus = "Khong tiem",
                    AppointmentDate = "2026-12-05", Shift = "Sang", Status = "Da hen",
                    CreatedAt = "2026-12-01T08:00:00", ReturnedAt = (string)null
                }},
                tombstones = new[] { new {
                    SyncId = tombstoneId, DeletedAtUtc = DateTime.UtcNow.ToString("o"),
                    RowVersion = 3L, DeletedByClientId = Guid.NewGuid().ToString("D")
                }}
            });
        }

        private long Scalar(string sql)
        {
            using (var connection = new SQLiteConnection(_connectionString))
            using (var command = connection.CreateCommand())
            {
                connection.Open();
                command.CommandText = sql;
                return Convert.ToInt64(command.ExecuteScalar());
            }
        }

        private string Text(string sql)
        {
            using (var connection = new SQLiteConnection(_connectionString))
            using (var command = connection.CreateCommand())
            {
                connection.Open();
                command.CommandText = sql;
                return Convert.ToString(command.ExecuteScalar());
            }
        }
    }
}
