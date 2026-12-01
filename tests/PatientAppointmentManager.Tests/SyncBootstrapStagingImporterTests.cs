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

        [TestInitialize]
        public void SetUp()
        {
            _path = Path.Combine(Path.GetTempPath(), "sohen-bootstrap-stage-" + Guid.NewGuid().ToString("N") + ".db");
            _connectionString = "Data Source=" + _path + ";Version=3;";
        }

        [TestCleanup]
        public void TearDown()
        {
            SQLiteConnection.ClearAllPools();
            try { if (File.Exists(_path)) File.Delete(_path); } catch { }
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
