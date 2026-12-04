namespace PatientAppointmentManager.Cloud
{
    /// <summary>
    /// Server identity and optimistic-concurrency revision for a cached local row.
    /// </summary>
    public sealed class CloudAppointmentIdentity
    {
        public long LocalId { get; set; }
        public string CloudId { get; set; }
        public string OrganizationId { get; set; }
        public long RowVersion { get; set; }
    }
}
