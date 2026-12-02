using System;
using System.Data.SQLite;
using System.IO;
using System.Web.Script.Serialization;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using PatientAppointmentManager.LanSync;

namespace PatientAppointmentManager.Tests
{
    [TestClass]
    public class SyncChangeApplierTests
    {
        private string _dbPath;
        private string _connectionString;
        private SyncChangeApplier _applier;
        private const string ServerKey = "https://lan-server.example/api/v1/";

        [TestInitialize]
        public void SetUp()
        {
            _dbPath = Path.Combine(Path.GetTempPath(), "sohen-pull-" + Guid.NewGuid().ToString("N") + ".db");
            _connectionString = "Data Source=" + _dbPath + ";Version=3;";
            using (var connection = new SQLiteConnection(_connectionString))
            using (var command = connection.CreateCommand())
            {
                connection.Open();
                command.CommandText = @"
CREATE TABLE Appointments(
 Id INTEGER PRIMARY KEY AUTOINCREMENT, PatientCode TEXT NOT NULL, PatientName TEXT NOT NULL,
 Department TEXT NOT NULL DEFAULT '', ExamCode TEXT NOT NULL DEFAULT '',
 ServiceName TEXT NOT NULL DEFAULT '', InjectionStatus TEXT NOT NULL DEFAULT '',
 AppointmentDate TEXT NOT NULL, Shift TEXT NOT NULL, Status TEXT NOT NULL,
 CreatedAt TEXT NOT NULL, ReturnedAt TEXT NULL, SyncId TEXT NOT NULL UNIQUE,
 RowVersion INTEGER NOT NULL DEFAULT 1);
CREATE TABLE Outbox(
 Sequence INTEGER PRIMARY KEY AUTOINCREMENT, OperationId TEXT NOT NULL UNIQUE,
 ClientId TEXT NOT NULL, AppointmentId TEXT NOT NULL, OperationType INTEGER NOT NULL,
 ProtectedPayload BLOB NOT NULL, ProtectedRequestBody BLOB NULL, ExpectedRowVersion INTEGER NULL,
 CreatedAtUtc TEXT NOT NULL, AttemptCount INTEGER NOT NULL DEFAULT 0,
 State INTEGER NOT NULL DEFAULT 0, LastError TEXT NOT NULL DEFAULT '');
CREATE TABLE SyncTombstones(
 SyncId TEXT PRIMARY KEY, DeletedAtUtc TEXT NOT NULL, RowVersion INTEGER NOT NULL,
 DeletedByClientId TEXT NOT NULL);
CREATE TABLE AuditLog(
 Id INTEGER PRIMARY KEY AUTOINCREMENT, AppointmentId INTEGER NOT NULL,
 Action TEXT NOT NULL, ActionAt TEXT NOT NULL, Note TEXT NOT NULL DEFAULT '');";
                command.ExecuteNonQuery();
            }
            _applier = new SyncChangeApplier(_connectionString);
            using (var connection = new SQLiteConnection(_connectionString))
            using (var command = connection.CreateCommand())
            {
                connection.Open();
                command.CommandText = @"INSERT INTO SyncBootstrapState
(ServerKey,State,SnapshotId,Watermark,Sha256,AppointmentCount,TombstoneCount,ActivatedAtUtc)
VALUES(@server,'Ready',@snapshot,0,@sha,0,0,@at)";
                command.Parameters.AddWithValue("@server", ServerKey);
                command.Parameters.AddWithValue("@snapshot", Guid.NewGuid().ToString("D"));
                command.Parameters.AddWithValue("@sha", new string('0', 64));
                command.Parameters.AddWithValue("@at", DateTime.UtcNow.ToString("o"));
                command.ExecuteNonQuery();
            }
        }

        [TestCleanup]
        public void TearDown()
        {
            SQLiteConnection.ClearAllPools();
            try { if (File.Exists(_dbPath)) File.Delete(_dbPath); } catch { }
        }

        [TestMethod]
        public void Apply_RejectsChangeWhenBootstrapIsNotReady()
        {
            using (var connection = new SQLiteConnection(_connectionString))
            using (var command = connection.CreateCommand())
            {
                connection.Open();
                command.CommandText = "DELETE FROM SyncBootstrapState WHERE ServerKey=@server";
                command.Parameters.AddWithValue("@server", ServerKey);
                command.ExecuteNonQuery();
            }

            string syncId = Guid.NewGuid().ToString("D");
            Assert.ThrowsException<InvalidOperationException>(() =>
                _applier.Apply(ServerKey, UpsertChange(1, syncId, 1, "2026-12-05", "Sáng")));

            Assert.AreEqual(0L, Scalar("SELECT COUNT(*) FROM Appointments"));
            Assert.AreEqual(0L, Scalar("SELECT COUNT(*) FROM SyncPullState"));
            Assert.AreEqual(0L, Scalar("SELECT COUNT(*) FROM Outbox"));
        }

        [TestMethod]
        public void Upsert_AppliesSnapshotAndCursor_WithoutCreatingOutbox()
        {
            string syncId = Guid.NewGuid().ToString("D");
            var result = _applier.Apply(ServerKey, UpsertChange(1, syncId, 1, "2026-12-05", "Sáng"));

            Assert.IsTrue(result.Applied);
            Assert.AreEqual(1L, result.Cursor);
            Assert.AreEqual(1L, Scalar("SELECT COUNT(*) FROM Appointments"));
            Assert.AreEqual(0L, Scalar("SELECT COUNT(*) FROM Outbox"));
            Assert.AreEqual(1L, Scalar("SELECT RowVersion FROM Appointments WHERE SyncId='" + syncId + "'"));
            Assert.AreEqual(1L, Scalar("SELECT Cursor FROM SyncPullState WHERE ServerKey='" + ServerKey + "'"));

            var replay = _applier.Apply(ServerKey, UpsertChange(1, syncId, 1, "2026-12-05", "Sáng"));
            Assert.IsTrue(replay.AlreadyApplied);
            Assert.AreEqual(1L, Scalar("SELECT COUNT(*) FROM Appointments"));
            Assert.AreEqual(0L, Scalar("SELECT COUNT(*) FROM Outbox"));
        }

        [TestMethod]
        public void NewerUpsert_UpdatesExistingRowAndPreservesLocalId()
        {
            string syncId = Guid.NewGuid().ToString("D");
            _applier.Apply(ServerKey, UpsertChange(1, syncId, 1, "2026-12-05", "Sáng"));
            long originalId = Scalar("SELECT Id FROM Appointments WHERE SyncId='" + syncId + "'");

            var result = _applier.Apply(ServerKey, UpsertChange(2, syncId, 2, "2026-12-06", "Chiều"));

            Assert.IsTrue(result.Applied);
            Assert.AreEqual(originalId, Scalar("SELECT Id FROM Appointments WHERE SyncId='" + syncId + "'"));
            Assert.AreEqual("2026-12-06", Text("SELECT AppointmentDate FROM Appointments WHERE SyncId='" + syncId + "'"));
            Assert.AreEqual(2L, Scalar("SELECT RowVersion FROM Appointments WHERE SyncId='" + syncId + "'"));
            Assert.AreEqual(0L, Scalar("SELECT COUNT(*) FROM Outbox"));
        }

        [TestMethod]
        public void Delete_RemovesAppointmentAndPersistsTombstoneAndCursor()
        {
            string syncId = Guid.NewGuid().ToString("D");
            _applier.Apply(ServerKey, UpsertChange(1, syncId, 1, "2026-12-05", "Sáng"));

            var result = _applier.Apply(ServerKey, DeleteChange(2, syncId, 2));

            Assert.IsTrue(result.Applied);
            Assert.AreEqual(0L, Scalar("SELECT COUNT(*) FROM Appointments WHERE SyncId='" + syncId + "'"));
            Assert.AreEqual(1L, Scalar("SELECT COUNT(*) FROM SyncTombstones WHERE SyncId='" + syncId + "'"));
            Assert.AreEqual(2L, Scalar("SELECT RowVersion FROM SyncTombstones WHERE SyncId='" + syncId + "'"));
            Assert.AreEqual(2L, Scalar("SELECT Cursor FROM SyncPullState WHERE ServerKey='" + ServerKey + "'"));
            Assert.AreEqual(0L, Scalar("SELECT COUNT(*) FROM Outbox"));
        }

        [TestMethod]
        public void PendingLocalOperation_BlocksIncomingChangeAndDoesNotAdvanceCursor()
        {
            string syncId = Guid.NewGuid().ToString("D");
            InsertLocalAppointment(syncId, 1);
            using (var connection = new SQLiteConnection(_connectionString))
            using (var command = connection.CreateCommand())
            {
                connection.Open();
                command.CommandText = @"INSERT INTO Outbox
(OperationId,ClientId,AppointmentId,OperationType,ProtectedPayload,CreatedAtUtc,State)
VALUES(@operation,@client,@appointment,1,@payload,@created,0)";
                command.Parameters.AddWithValue("@operation", Guid.NewGuid().ToString("D"));
                command.Parameters.AddWithValue("@client", Guid.NewGuid().ToString("D"));
                command.Parameters.AddWithValue("@appointment", syncId);
                command.Parameters.Add("@payload", System.Data.DbType.Binary).Value = new byte[] { 1, 2, 3 };
                command.Parameters.AddWithValue("@created", DateTime.UtcNow.ToString("o"));
                command.ExecuteNonQuery();
            }

            var result = _applier.Apply(ServerKey, UpsertChange(1, syncId, 2, "2026-12-08", "Chiều"));

            Assert.IsTrue(result.BlockedByLocalPendingOperation);
            Assert.AreEqual(0L, result.Cursor);
            Assert.AreEqual("2026-12-01", Text("SELECT AppointmentDate FROM Appointments WHERE SyncId='" + syncId + "'"));
            Assert.AreEqual(1L, Scalar("SELECT COUNT(*) FROM SyncIncomingConflicts"));
            Assert.AreEqual(0L, Scalar("SELECT COUNT(*) FROM SyncPullState"));
        }

        [TestMethod]
        public void SequenceGap_IsRejectedWithoutAdvancingCursor()
        {
            string syncId = Guid.NewGuid().ToString("D");
            Assert.ThrowsException<InvalidDataException>(() =>
                _applier.Apply(ServerKey, UpsertChange(2, syncId, 1, "2026-12-05", "Sáng")));
            Assert.AreEqual(0L, Scalar("SELECT COUNT(*) FROM SyncPullState"));
            Assert.AreEqual(0L, Scalar("SELECT COUNT(*) FROM Appointments"));
        }

        [TestMethod]
        public void InvalidSnapshot_DoesNotAdvanceCursor()
        {
            string syncId = Guid.NewGuid().ToString("D");
            string invalid = new JavaScriptSerializer().Serialize(new {
                sequence = 1, syncId = syncId, changeType = "upsert", rowVersion = 2,
                snapshot = new JavaScriptSerializer().Serialize(new {
                    SyncId = syncId, RowVersion = 1, PatientCode = "BN001",
                    PatientName = "TEST", Department = "CT", ExamCode = "CT",
                    ServiceName = "CT", InjectionStatus = "Không tiêm",
                    AppointmentDate = "2026-12-05", Shift = "Sáng", Status = "Đã hẹn",
                    CreatedAt = "2026-12-01T08:00:00", ReturnedAt = (string)null
                })
            });
            Assert.ThrowsException<InvalidDataException>(() => _applier.Apply(ServerKey, invalid));
            Assert.AreEqual(0L, Scalar("SELECT COUNT(*) FROM SyncPullState"));
            Assert.AreEqual(0L, Scalar("SELECT COUNT(*) FROM Appointments"));
        }

        private string UpsertChange(long sequence, string syncId, long version, string date, string shift)
        {
            return new JavaScriptSerializer().Serialize(new {
                sequence = sequence, syncId = syncId, changeType = "upsert", rowVersion = version,
                snapshot = new JavaScriptSerializer().Serialize(new {
                    PatientCode = "BN001", PatientName = "BENH NHAN GIA",
                    Department = "Khoa Chan Doan", ExamCode = "CT01", ServiceName = "Chup CLVT",
                    InjectionStatus = "Khong tiem", AppointmentDate = date, Shift = shift,
                    Status = "Đã hẹn", CreatedAt = "2026-12-01T08:00:00",
                    ReturnedAt = (string)null, SyncId = syncId, RowVersion = version
                })
            });
        }

        private string DeleteChange(long sequence, string syncId, long version)
        {
            return new JavaScriptSerializer().Serialize(new {
                sequence = sequence, syncId = syncId, changeType = "delete", rowVersion = version,
                snapshot = new JavaScriptSerializer().Serialize(new {
                    syncId = syncId, deleted = true, rowVersion = version,
                    deletedAtUtc = DateTime.UtcNow.ToString("o")
                })
            });
        }

        private void InsertLocalAppointment(string syncId, long version)
        {
            using (var connection = new SQLiteConnection(_connectionString))
            using (var command = connection.CreateCommand())
            {
                connection.Open();
                command.CommandText = @"INSERT INTO Appointments
(PatientCode,PatientName,Department,ExamCode,ServiceName,InjectionStatus,AppointmentDate,
Shift,Status,CreatedAt,SyncId,RowVersion)
VALUES('BN001','LOCAL','CT','CT','CT','Không tiêm','2026-12-01','Sáng','Đã hẹn',
'2026-12-01T08:00:00',@syncId,@version)";
                command.Parameters.AddWithValue("@syncId", syncId);
                command.Parameters.AddWithValue("@version", version);
                command.ExecuteNonQuery();
            }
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