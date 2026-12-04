using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace PatientAppointmentManager.Cloud
{
    // Read-only representation of the server row. CloudId remains separate
    // from the legacy SQLite INTEGER key used by existing screens.
    public sealed class CloudAppointmentRecord
    {
        public string CloudId { get; set; }
        public string OrganizationId { get; set; }
        public long? LegacyLocalId { get; set; }
        public string PatientCode { get; set; }
        public string PatientName { get; set; }
        public string Department { get; set; }
        public string ExamCode { get; set; }
        public string ServiceName { get; set; }
        public string InjectionStatus { get; set; }
        public DateTime AppointmentDate { get; set; }
        public string Shift { get; set; }
        public string Status { get; set; }
        public DateTime CreatedAt { get; set; }
        public DateTime? ReturnedAt { get; set; }
        public long RowVersion { get; set; }
        public DateTime UpdatedAt { get; set; }
        public DateTime? DeletedAt { get; set; }
    }

    // Reads authoritative rows via authenticated PostgREST. It intentionally
    // does not mutate SQLite or switch the application's active data source.
    public sealed class SupabaseAppointmentReadClient : IDisposable
    {
        private const int PageSize = 500;
        private const int MaximumRows = 100000;
        private readonly SupabaseOptions _options;
        private readonly SupabaseAuthClient _auth;
        private readonly HttpClient _http;
        private bool _disposed;

        public SupabaseAppointmentReadClient(SupabaseOptions options, SupabaseAuthClient auth)
        {
            _options = options ?? throw new ArgumentNullException(nameof(options));
            _auth = auth ?? throw new ArgumentNullException(nameof(auth));
            if (!_options.IsConfigured)
                throw new InvalidOperationException("Chưa cấu hình Supabase.");

            _http = new HttpClient();
            _http.Timeout = TimeSpan.FromSeconds(30);
            _http.DefaultRequestHeaders.TryAddWithoutValidation("apikey", _options.PublishableKey);
            _http.DefaultRequestHeaders.Accept.Add(
                new MediaTypeWithQualityHeaderValue("application/json"));
        }

        public async Task<IList<CloudAppointmentRecord>> GetActiveAppointmentsAsync(
            Guid organizationId, CancellationToken cancellationToken)
        {
            ThrowIfDisposed();
            if (organizationId == Guid.Empty)
                throw new ArgumentException("Organization ID không hợp lệ.", nameof(organizationId));

            string token = await _auth.GetValidAccessTokenAsync(cancellationToken)
                .ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(token))
                throw new InvalidOperationException("Phiên Supabase hết hạn hoặc chưa đăng nhập.");

            var all = new List<CloudAppointmentRecord>();
            int offset = 0;
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string query =
                    "rest/v1/appointments"
                    + "?select=id,organization_id,legacy_local_id,patient_code,patient_name,department,exam_code,service_name,injection_status,appointment_date,shift,status,created_at,returned_at,row_version,updated_at,deleted_at"
                    + "&organization_id=eq." + Uri.EscapeDataString(organizationId.ToString("D"))
                    + "&deleted_at=is.null"
                    + "&order=appointment_date.asc,created_at.desc,id.asc"
                    + "&limit=" + PageSize.ToString(CultureInfo.InvariantCulture)
                    + "&offset=" + offset.ToString(CultureInfo.InvariantCulture);

                using (var request = new HttpRequestMessage(HttpMethod.Get, _options.BuildUri(query)))
                {
                    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                    request.Headers.TryAddWithoutValidation("Range-Unit", "items");
                    request.Headers.TryAddWithoutValidation("Range",
                        offset.ToString(CultureInfo.InvariantCulture) + "-"
                        + (offset + PageSize - 1).ToString(CultureInfo.InvariantCulture));

                    using (HttpResponseMessage response = await _http.SendAsync(
                        request, cancellationToken).ConfigureAwait(false))
                    {
                        string body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                        if (!response.IsSuccessStatusCode)
                            throw new HttpRequestException(
                                "Không đọc được danh sách lịch từ máy chủ (HTTP "
                                + ((int)response.StatusCode).ToString(CultureInfo.InvariantCulture) + ").");

                        object parsed = new JavaScriptSerializer().DeserializeObject(body);
                        var rows = parsed as object[];
                        if (rows == null)
                            throw new InvalidOperationException("Máy chủ trả về danh sách lịch không hợp lệ.");

                        foreach (object row in rows)
                        {
                            var values = row as Dictionary<string, object>;
                            if (values == null)
                                throw new InvalidOperationException("Một bản ghi lịch từ máy chủ không hợp lệ.");
                            all.Add(ParseRecord(values));
                            if (all.Count > MaximumRows)
                                throw new InvalidOperationException(
                                    "Danh sách lịch vượt giới hạn tải an toàn; cần đồng bộ theo khoảng ngày.");
                        }

                        if (rows.Length < PageSize) return all;
                    }
                }
                offset += PageSize;
            }
        }

        private static CloudAppointmentRecord ParseRecord(Dictionary<string, object> v)
        {
            return new CloudAppointmentRecord
            {
                CloudId = ReadString(v, "id"),
                OrganizationId = ReadString(v, "organization_id"),
                LegacyLocalId = ReadNullableLong(v, "legacy_local_id"),
                PatientCode = ReadString(v, "patient_code"),
                PatientName = ReadString(v, "patient_name"),
                Department = ReadString(v, "department"),
                ExamCode = ReadString(v, "exam_code"),
                ServiceName = ReadString(v, "service_name"),
                InjectionStatus = ReadString(v, "injection_status"),
                AppointmentDate = ReadDate(v, "appointment_date", false).Value,
                Shift = ReadString(v, "shift"),
                Status = ReadString(v, "status"),
                CreatedAt = ReadDate(v, "created_at", false).Value,
                ReturnedAt = ReadDate(v, "returned_at", true),
                RowVersion = ReadLong(v, "row_version"),
                UpdatedAt = ReadDate(v, "updated_at", false).Value,
                DeletedAt = ReadDate(v, "deleted_at", true)
            };
        }

        private static string ReadString(Dictionary<string, object> v, string key)
        {
            object value;
            return v.TryGetValue(key, out value) && value != null
                ? Convert.ToString(value, CultureInfo.InvariantCulture) : null;
        }

        private static long ReadLong(Dictionary<string, object> v, string key)
        {
            long value;
            return long.TryParse(ReadString(v, key), NumberStyles.Integer,
                CultureInfo.InvariantCulture, out value) ? value : 0L;
        }

        private static long? ReadNullableLong(Dictionary<string, object> v, string key)
        {
            string raw = ReadString(v, key);
            if (string.IsNullOrWhiteSpace(raw)) return null;
            long value;
            if (!long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out value))
                throw new InvalidOperationException("Khóa lịch cũ từ máy chủ không hợp lệ.");
            return value;
        }

        private static DateTime? ReadDate(
            Dictionary<string, object> v, string key, bool nullable)
        {
            string raw = ReadString(v, key);
            if (string.IsNullOrWhiteSpace(raw))
            {
                if (nullable) return null;
                throw new InvalidOperationException("Máy chủ thiếu trường thời gian bắt buộc.");
            }
            DateTime value;
            if (!DateTime.TryParse(raw, CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind | DateTimeStyles.AllowWhiteSpaces, out value))
                throw new InvalidOperationException("Trường thời gian từ máy chủ không hợp lệ: " + key);
            return value;
        }

        private void ThrowIfDisposed()
        {
            if (_disposed) throw new ObjectDisposedException(nameof(SupabaseAppointmentReadClient));
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _http.Dispose();
        }
    }
}