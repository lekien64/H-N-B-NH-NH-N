using System;

namespace PatientAppointmentManager.LanSync
{
    /// <summary>
    /// Runtime options for the LAN API. The HTTPS certificate must already be
    /// installed and bound by the hospital IT administrator.
    /// </summary>
    public sealed class LanServerOptions
    {
        public string HttpsPrefix { get; set; }
        public string ProtectedToken { get; set; }
        public string ClientId { get; set; }
        public string Role { get; set; }

        public bool IsValid()
        {
            Uri uri;
            return !string.IsNullOrWhiteSpace(HttpsPrefix)
                && Uri.TryCreate(HttpsPrefix, UriKind.Absolute, out uri)
                && uri.Scheme == Uri.UriSchemeHttps
                && uri.IsLoopback == false
                && HttpsPrefix.EndsWith("/", StringComparison.Ordinal)
                && !string.IsNullOrWhiteSpace(ProtectedToken)
                && !string.IsNullOrWhiteSpace(ClientId)
                && (Role == "scheduler" || Role == "returner" || Role == "admin");
        }
    }
}
