using System;
namespace PatientAppointmentManager.LanSync
{
    public enum OfflineOperationType { CreateAppointment = 1, ChangeAppointment = 2, ReturnAppointment = 3, DeleteAppointment = 4 }
    public enum OfflineOperationState { Pending = 0, Sending = 1, Synced = 2, Conflict = 3, Failed = 4 }
    public sealed class OfflineSyncOperation
    {
        public string OperationId { get; set; }
        public string ClientId { get; set; }
        public string AppointmentId { get; set; }
        public OfflineOperationType OperationType { get; set; }
        public string PayloadJson { get; set; }
        // Exact UTF-8 JSON sent on every retry; decrypted only in memory.
        public string RequestBody { get; set; }
        public long? ExpectedRowVersion { get; set; }
        public DateTime CreatedAtUtc { get; set; }
        public int AttemptCount { get; set; }
        public OfflineOperationState State { get; set; }
        public string LastError { get; set; }
    }
    public sealed class OfflineSyncSummary
    {
        public int Pending { get; set; }
        public int Sending { get; set; }
        public int Synced { get; set; }
        public int Conflicts { get; set; }
        public int Failed { get; set; }
    }
}
