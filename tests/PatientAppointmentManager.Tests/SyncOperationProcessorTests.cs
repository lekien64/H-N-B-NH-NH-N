using System;
using System.Data.SQLite;
using System.IO;
using System.Web.Script.Serialization;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using PatientAppointmentManager.LanSync;

namespace PatientAppointmentManager.Tests
{
    [TestClass]
    public class SyncOperationProcessorTests
    {
        private string _dbPath;
        private string _connectionString;
        private SyncOperationProcessor _processor;
        private const string ClientId = "11111111-1111-4111-8111-111111111111";
        private const string AppointmentId = "22222222-2222-4222-8222-222222222222";

        [TestInitialize]
        public void SetUp()
        {
            _dbPath = Path.Combine(Path.GetTempPath(), "sohen-sync-" + Guid.NewGuid().ToString("N") + ".db");
            _connectionString = "Data Source=" + _dbPath + ";Version=3;";
            using (var c = new SQLiteConnection(_connectionString))
            {
                c.Open();
                using (var cmd = c.CreateCommand())
                {
                    cmd.CommandText = @"
CREATE TABLE Appointments(
 Id INTEGER PRIMARY KEY AUTOINCREMENT, PatientCode TEXT NOT NULL, PatientName TEXT NOT NULL,
 Department TEXT NOT NULL DEFAULT '', ExamCode TEXT NOT NULL DEFAULT '', ServiceName TEXT NOT NULL DEFAULT '',
 InjectionStatus TEXT NOT NULL DEFAULT '', AppointmentDate TEXT NOT NULL, Shift TEXT NOT NULL,
 Status TEXT NOT NULL, CreatedAt TEXT NOT NULL, ReturnedAt TEXT NULL, SyncId TEXT UNIQUE, RowVersion INTEGER NOT NULL);
CREATE TABLE AuditLog(Id INTEGER PRIMARY KEY AUTOINCREMENT, AppointmentId INTEGER NOT NULL,
 Action TEXT NOT NULL, ActionAt TEXT NOT NULL, Note TEXT NOT NULL DEFAULT '');
CREATE TABLE SyncOperations(OperationId TEXT PRIMARY KEY, ClientId TEXT NOT NULL,
 AppointmentSyncId TEXT NOT NULL, OperationType INTEGER NOT NULL, RequestHash TEXT NOT NULL,
 ResponseJson TEXT NOT NULL, AppliedAtUtc TEXT NOT NULL);
CREATE TABLE SyncTombstones(SyncId TEXT PRIMARY KEY, DeletedAtUtc TEXT NOT NULL,
 RowVersion INTEGER NOT NULL, DeletedByClientId TEXT NOT NULL);
CREATE TABLE SyncChanges(Sequence INTEGER PRIMARY KEY AUTOINCREMENT, SyncId TEXT NOT NULL,
 ChangeType TEXT NOT NULL, RowVersion INTEGER NOT NULL, SnapshotJson TEXT NOT NULL, ChangedAtUtc TEXT NOT NULL);";
                    cmd.ExecuteNonQuery();
                }
            }
            _processor = new SyncOperationProcessor(_connectionString);
        }

        [TestCleanup]
        public void TearDown()
        {
            SQLiteConnection.ClearAllPools();
            try { if (File.Exists(_dbPath)) File.Delete(_dbPath); } catch { }
        }

        [TestMethod]
        public void CreateAndReplay_AppliesOnce_AndMarksReplay()
        {
            string operationId = Guid.NewGuid().ToString("D");
            string body = CreateBody(operationId, AppointmentId);
            var request = SyncOperationRequest.ParseAndValidate(body, operationId, ClientId);

            var first = _processor.Apply(request, ClientId);
            var replay = _processor.Apply(request, ClientId);

            Assert.IsFalse(first.Replayed);
            Assert.IsTrue(replay.Replayed);
            Assert.IsTrue(first.ResponseJson.Contains("\"replayed\":false"));
            Assert.IsTrue(replay.ResponseJson.Contains("\"replayed\":true"));
            Assert.AreEqual(1, Scalar("SELECT COUNT(*) FROM Appointments"));
            Assert.AreEqual(1, Scalar("SELECT COUNT(*) FROM SyncOperations"));
        }

        [TestMethod]
        public void ReusedOperationIdWithDifferentBody_IsRejected()
        {
            string operationId = Guid.NewGuid().ToString("D");
            var first = SyncOperationRequest.ParseAndValidate(CreateBody(operationId, AppointmentId),
                operationId, ClientId);
            _processor.Apply(first, ClientId);

            string changed = CreateBody(operationId, AppointmentId).Replace("BN001", "BN002");
            var second = SyncOperationRequest.ParseAndValidate(changed, operationId, ClientId);
            Assert.ThrowsException<SyncOperationConflictException>(() => _processor.Apply(second, ClientId));
            Assert.AreEqual(1, Scalar("SELECT COUNT(*) FROM Appointments"));
        }

        [TestMethod]
        public void WrongAuthenticatedClient_IsRejected()
        {
            string operationId = Guid.NewGuid().ToString("D");
            var request = SyncOperationRequest.ParseAndValidate(CreateBody(operationId,
                AppointmentId), operationId, ClientId);
            Assert.ThrowsException<UnauthorizedAccessException>(() => _processor.Apply(request,
                "33333333-3333-4333-8333-333333333333"));
            Assert.AreEqual(0, Scalar("SELECT COUNT(*) FROM Appointments"));
        }

        [TestMethod]
        public void ChangeReturnDelete_AdvanceVersionsAndCreateTombstone()
        {
            string createId = Guid.NewGuid().ToString("D");
            var create = SyncOperationRequest.ParseAndValidate(CreateBody(createId, AppointmentId), createId, ClientId);
            _processor.Apply(create, ClientId);

            string changeId = Guid.NewGuid().ToString("D");
            var change = SyncOperationRequest.ParseAndValidate(OperationBody(changeId, AppointmentId,
                "ChangeAppointment", 1, new {
                    syncId = AppointmentId, appointmentDate = "2026-12-03", shift = "Chiều",
                    expectedRowVersion = 1, rowVersion = 2
                }), changeId, ClientId);
            Assert.AreEqual(2L, ReadVersion(_processor.Apply(change, ClientId).ResponseJson));

            string returnId = Guid.NewGuid().ToString("D");
            var returned = SyncOperationRequest.ParseAndValidate(OperationBody(returnId, AppointmentId,
                "ReturnAppointment", 2, new {
                    syncId = AppointmentId, status = "Đã trả lịch", returnedAt = "2026-12-01T09:15:00",
                    expectedRowVersion = 2, rowVersion = 3
                }), returnId, ClientId);
            Assert.AreEqual(3L, ReadVersion(_processor.Apply(returned, ClientId).ResponseJson));

            string deleteId = Guid.NewGuid().ToString("D");
            var deleted = SyncOperationRequest.ParseAndValidate(OperationBody(deleteId, AppointmentId,
                "DeleteAppointment", 3, new {
                    syncId = AppointmentId, deletedAt = DateTime.UtcNow.ToString("o"),
                    expectedRowVersion = 3
                }), deleteId, ClientId);
            Assert.AreEqual(4L, ReadVersion(_processor.Apply(deleted, ClientId).ResponseJson));
            Assert.AreEqual(0, Scalar("SELECT COUNT(*) FROM Appointments"));
            Assert.AreEqual(1, Scalar("SELECT COUNT(*) FROM SyncTombstones"));
            Assert.AreEqual(4, Scalar("SELECT COUNT(*) FROM SyncOperations"));
            Assert.AreEqual(4, Scalar("SELECT COUNT(*) FROM SyncChanges"));
            Assert.AreEqual(1, Scalar("SELECT COUNT(*) FROM SyncChanges WHERE ChangeType='delete'"));
        }

        [TestMethod]
        public void ConcurrentDuplicateOperation_AppliesExactlyOnce()
        {
            string operationId = Guid.NewGuid().ToString("D");
            string body = CreateBody(operationId, AppointmentId);
            var request = SyncOperationRequest.ParseAndValidate(body, operationId, ClientId);

            var first = System.Threading.Tasks.Task.Run(() => _processor.Apply(request, ClientId));
            var second = System.Threading.Tasks.Task.Run(() => _processor.Apply(request, ClientId));
            System.Threading.Tasks.Task.WaitAll(first, second);

            Assert.AreEqual(1, Scalar("SELECT COUNT(*) FROM Appointments"));
            Assert.AreEqual(1, Scalar("SELECT COUNT(*) FROM SyncOperations"));
            Assert.AreEqual(1, Scalar("SELECT COUNT(*) FROM SyncChanges"));
            Assert.AreEqual(1, Scalar("SELECT COUNT(*) FROM AuditLog"));
            Assert.AreEqual(first.Result.Replayed ^ second.Result.Replayed, true);
        }

        [TestMethod]
        public void ReplayedDelete_ReturnsStoredResultWithoutRecreatingRows()
        {
            string createId = Guid.NewGuid().ToString("D");
            var create = SyncOperationRequest.ParseAndValidate(
                CreateBody(createId, AppointmentId), createId, ClientId);
            _processor.Apply(create, ClientId);

            string deleteId = Guid.NewGuid().ToString("D");
            var delete = SyncOperationRequest.ParseAndValidate(OperationBody(deleteId, AppointmentId,
                "DeleteAppointment", 1, new {
                    syncId = AppointmentId, deletedAt = DateTime.UtcNow.ToString("o"),
                    expectedRowVersion = 1
                }), deleteId, ClientId);

            var first = _processor.Apply(delete, ClientId);
            var replay = _processor.Apply(delete, ClientId);

            Assert.IsFalse(first.Replayed);
            Assert.IsTrue(replay.Replayed);
            Assert.AreEqual(0, Scalar("SELECT COUNT(*) FROM Appointments"));
            Assert.AreEqual(1, Scalar("SELECT COUNT(*) FROM SyncTombstones"));
            Assert.AreEqual(2, Scalar("SELECT COUNT(*) FROM SyncChanges"));
            Assert.AreEqual(2, Scalar("SELECT COUNT(*) FROM SyncOperations"));
        }

        [TestMethod]
        public void StaleRowVersion_IsRejectedWithoutChangingAppointment()
        {
            string createId = Guid.NewGuid().ToString("D");
            var create = SyncOperationRequest.ParseAndValidate(CreateBody(createId, AppointmentId), createId, ClientId);
            _processor.Apply(create, ClientId);

            string changeId = Guid.NewGuid().ToString("D");
            var stale = SyncOperationRequest.ParseAndValidate(OperationBody(changeId, AppointmentId,
                "ChangeAppointment", 7, new {
                    syncId = AppointmentId, appointmentDate = "2026-12-04", shift = "Sáng",
                    expectedRowVersion = 7, rowVersion = 8
                }), changeId, ClientId);
            Assert.ThrowsException<SyncOperationConflictException>(() => _processor.Apply(stale, ClientId));
            Assert.AreEqual(1, Scalar("SELECT RowVersion FROM Appointments WHERE SyncId='" + AppointmentId + "'"));
            Assert.AreEqual(1, Scalar("SELECT COUNT(*) FROM SyncOperations"));
        }

        private static long ReadVersion(string responseJson)
        {
            var data = new JavaScriptSerializer().DeserializeObject(responseJson)
                as System.Collections.Generic.Dictionary<string, object>;
            return Convert.ToInt64(data["rowVersion"]);
        }

        private static string OperationBody(string operationId, string appointmentId,
            string operationType, long expectedVersion, object payload)
        {
            return new JavaScriptSerializer().Serialize(new {
                operationId = operationId, clientId = ClientId, appointmentId = appointmentId,
                operationType = operationType, expectedRowVersion = (long?)expectedVersion,
                createdAtUtc = DateTime.UtcNow.ToString("o"), payload = payload
            });
        }

        private long Scalar(string sql)
        {
            using (var c = new SQLiteConnection(_connectionString))
            using (var cmd = c.CreateCommand())
            {
                c.Open(); cmd.CommandText = sql; return Convert.ToInt64(cmd.ExecuteScalar());
            }
        }

        private static string CreateBody(string operationId, string appointmentId)
        {
            var serializer = new JavaScriptSerializer();
            return serializer.Serialize(new {
                operationId = operationId,
                clientId = ClientId,
                appointmentId = appointmentId,
                operationType = "CreateAppointment",
                expectedRowVersion = (long?)null,
                createdAtUtc = DateTime.UtcNow.ToString("o"),
                payload = new {
                    syncId = appointmentId, patientCode = "BN001", patientName = "BENH NHAN GIA",
                    department = "Khoa Chan Doan", examCode = "CT01", serviceName = "Chup CLVT",
                    injectionStatus = "Khong tiem", appointmentDate = "2026-12-02",
                    shift = "Sáng", status = "Đã hẹn", createdAt = "2026-12-01T08:30:00",
                    rowVersion = 1
                }
            });
        }
    }
}