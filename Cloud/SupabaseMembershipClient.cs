using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace PatientAppointmentManager.Cloud
{
    // Reads only the signed-in user's own organization memberships through RLS.
    public sealed class SupabaseMembershipClient : IDisposable
    {
        private readonly SupabaseOptions _options;
        private readonly SupabaseAuthClient _auth;
        private readonly HttpClient _http;
        private bool _disposed;

        public SupabaseMembershipClient(SupabaseOptions options, SupabaseAuthClient auth)
        {
            _options = options ?? throw new ArgumentNullException(nameof(options));
            _auth = auth ?? throw new ArgumentNullException(nameof(auth));
            if (!_options.IsConfigured)
                throw new InvalidOperationException("Chưa cấu hình Supabase.");

            _http = new HttpClient();
            _http.Timeout = TimeSpan.FromSeconds(20);
            _http.DefaultRequestHeaders.TryAddWithoutValidation("apikey", _options.PublishableKey);
            _http.DefaultRequestHeaders.Accept.Add(
                new MediaTypeWithQualityHeaderValue("application/json"));
        }

        public async Task<List<OrganizationMembership>> GetMyMembershipsAsync(
            CancellationToken cancellationToken)
        {
            ThrowIfDisposed();
            SupabaseSession session = _auth.GetStoredSession();
            if (session == null || string.IsNullOrWhiteSpace(session.UserId))
                return new List<OrganizationMembership>();

            string token = await _auth.GetValidAccessTokenAsync(cancellationToken)
                .ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(token))
                return new List<OrganizationMembership>();

            string path = "rest/v1/organization_members?select=organization_id,role&user_id=eq."
                + Uri.EscapeDataString(session.UserId);

            using (var request = new HttpRequestMessage(HttpMethod.Get, _options.BuildUri(path)))
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                using (HttpResponseMessage response = await _http.SendAsync(
                    request, cancellationToken).ConfigureAwait(false))
                {
                    string body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                    if (!response.IsSuccessStatusCode)
                        throw new HttpRequestException(
                            "Không thể kiểm tra quyền tổ chức (HTTP " +
                            ((int)response.StatusCode).ToString() + ").");

                    var rows = new JavaScriptSerializer().Deserialize<List<Dictionary<string, object>>>(body)
                        ?? new List<Dictionary<string, object>>();
                    var result = new List<OrganizationMembership>();

                    foreach (var row in rows)
                    {
                        object org;
                        object role;
                        if (!row.TryGetValue("organization_id", out org)
                            || !row.TryGetValue("role", out role)
                            || org == null || role == null)
                            continue;

                        result.Add(new OrganizationMembership
                        {
                            OrganizationId = Convert.ToString(org),
                            Role = Convert.ToString(role)
                        });
                    }
                    return result;
                }
            }
        }

        private void ThrowIfDisposed()
        {
            if (_disposed) throw new ObjectDisposedException(nameof(SupabaseMembershipClient));
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _http.Dispose();
        }
    }
}
