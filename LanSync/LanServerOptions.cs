using System;

namespace PatientAppointmentManager.LanSync
{
    /// <summary>
    /// Runtime options for the LAN API. The HTTP listener is intended for isolated LAN testing only.
    /// </summary>
    public sealed class LanServerOptions
    {
        public string HttpPrefix { get; set; }

        // Compatibility alias for older callers. The value is now an HTTP prefix.
        public string HttpsPrefix { get { return HttpPrefix; } set { HttpPrefix = value; } }
        public string ProtectedToken { get; set; }
        public string ClientId { get; set; }
        public string Role { get; set; }
        public bool HealthOnly { get; set; }

        public bool IsValid()
        {
            Uri uri;
            return !string.IsNullOrWhiteSpace(HttpPrefix)
                && Uri.TryCreate(HttpPrefix, UriKind.Absolute, out uri)
                && uri.Scheme == Uri.UriSchemeHttp
                && uri.IsLoopback == false
                && HttpPrefix.EndsWith("/", StringComparison.Ordinal)
                && !string.IsNullOrWhiteSpace(ProtectedToken)
                && !string.IsNullOrWhiteSpace(ClientId)
                && (Role == "scheduler" || Role == "returner" || Role == "admin");
        }
    }
}
