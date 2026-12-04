using System;

namespace PatientAppointmentManager.Cloud
{
    [Serializable]
    public sealed class SupabaseSession
    {
        public string AccessToken { get; set; }
        public string RefreshToken { get; set; }
        public string TokenType { get; set; }
        public string UserId { get; set; }
        public string Email { get; set; }
        public DateTime ExpiresAtUtc { get; set; }
    }
}
