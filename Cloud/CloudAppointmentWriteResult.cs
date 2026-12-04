namespace PatientAppointmentManager.Cloud
{
    public sealed class CloudAppointmentWriteResult
    {
        public string Result { get; set; }
        public string AppointmentId { get; set; }
        public long RowVersion { get; set; }
        public string Status { get; set; }
        public string PatientCode { get; set; }
        public string PatientName { get; set; }
        public string ExamCode { get; set; }
        public string ServiceName { get; set; }
        public string InjectionStatus { get; set; }
        public string AppointmentDate { get; set; }
        public string Shift { get; set; }
        public string ReturnedAt { get; set; }
        public string DeletedAt { get; set; }

        public bool IsDuplicate
        {
            get { return Result == "duplicate"; }
        }

        public bool IsCreated
        {
            get { return Result == "created"; }
        }
    }
}
