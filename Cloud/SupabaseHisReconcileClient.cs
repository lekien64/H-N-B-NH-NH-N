using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace PatientAppointmentManager.Cloud
{
    public sealed class HisAppointmentPair
    {
        public string PatientCode { get; set; }
        public string ServiceName { get; set; }
    }

    public sealed class HisReconcileResult
    {
        public int Updated { get; set; }
        public int Waiting { get; set; }
        public int Cancelled { get; set; }
    }

    // Calls the security-definer RPC. The caller must pass only a complete,
    // count-verified HIS snapshot, never a partially collected table.
    public sealed class SupabaseHisReconcileClient : IDisposable
    {
        private readonly SupabaseOptions _options;
        private readonly SupabaseAuthClient _auth;
        private readonly HttpClient _http;
        private bool _disposed;

        public SupabaseHisReconcileClient(SupabaseOptions options, SupabaseAuthClient auth)
        {
            _options = options ?? throw new ArgumentNullException(nameof(options));
            _auth = auth ?? throw new ArgumentNullException(nameof(auth));
            if (!_options.IsConfigured)
                throw new InvalidOperationException("Chưa cấu hình Supabase.");

            _http = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
            _http.DefaultRequestHeaders.TryAddWithoutValidation("apikey", _options.PublishableKey);
            _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        }

        public async Task<HisReconcileResult> ReconcileAsync(
            Guid organizationId, IList<HisAppointmentPair> pairs,
            CancellationToken cancellationToken)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(SupabaseHisReconcileClient));
            if (organizationId == Guid.Empty)
                throw new ArgumentException("Organization ID không hợp lệ.", nameof(organizationId));
            if (pairs == null || pairs.Count == 0)
                throw new ArgumentException("Danh sách HIS đã xác minh đang trống.", nameof(pairs));

            var jsonPairs = new List<Dictionary<string, object>>();
            foreach (HisAppointmentPair pair in pairs)
            {
                if (pair == null || string.IsNullOrWhiteSpace(pair.PatientCode)
                    || string.IsNullOrWhiteSpace(pair.ServiceName))
                    throw new ArgumentException("Có chỉ định thiếu Mã BN hoặc tên dịch vụ; không thể đối soát.");
                jsonPairs.Add(new Dictionary<string, object>
                {
                    { "patient_code", pair.PatientCode.Trim() },
                    { "service_name", pair.ServiceName.Trim() }
                });
            }

            string token = await _auth.GetValidAccessTokenAsync(cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(token))
                throw new InvalidOperationException("Phiên Supabase hết hạn hoặc chưa đăng nhập.");

            var payload = new Dictionary<string, object>
            {
                { "p_organization_id", organizationId.ToString("D") },
                { "p_his_pairs", jsonPairs }
            };
            string body = new JavaScriptSerializer().Serialize(payload);
            using (var request = new HttpRequestMessage(
                HttpMethod.Post, _options.BuildUri("rest/v1/rpc/reconcile_his_appointments")))
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                request.Content = new StringContent(body, Encoding.UTF8, "application/json");
                using (HttpResponseMessage response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false))
                {
                    string responseBody = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                    if (!response.IsSuccessStatusCode)
                        throw new HttpRequestException("Đối soát HIS trên máy chủ thất bại (HTTP "
                            + ((int)response.StatusCode).ToString(CultureInfo.InvariantCulture) + ").");

                    var values = new JavaScriptSerializer()
                        .Deserialize<Dictionary<string, object>>(responseBody);
                    if (values == null)
                        throw new InvalidOperationException("Máy chủ trả kết quả đối soát không hợp lệ.");

                    return new HisReconcileResult
                    {
                        Updated = ReadInt(values, "updated"),
                        Waiting = ReadInt(values, "waiting"),
                        Cancelled = ReadInt(values, "cancelled")
                    };
                }
            }
        }

        private static int ReadInt(Dictionary<string, object> values, string key)
        {
            object raw;
            int value;
            return values.TryGetValue(key, out raw)
                && int.TryParse(Convert.ToString(raw, CultureInfo.InvariantCulture),
                    NumberStyles.Integer, CultureInfo.InvariantCulture, out value)
                ? value : 0;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _http.Dispose();
        }
    }
}
