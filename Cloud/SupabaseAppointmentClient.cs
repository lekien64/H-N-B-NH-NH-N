using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using PatientAppointmentManager.Models;

namespace PatientAppointmentManager.Cloud
{
    // All appointment writes go through the role-checked PostgreSQL RPC API.
    // The caller creates one requestId per user action and reuses it on retries.
    public sealed class SupabaseAppointmentClient : IDisposable
    {
        private readonly SupabaseOptions _options;
        private readonly SupabaseAuthClient _auth;
        private readonly HttpClient _http;
        private bool _disposed;

        public SupabaseAppointmentClient(SupabaseOptions options, SupabaseAuthClient auth)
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

        public Task<CloudAppointmentWriteResult> CreateAsync(
            Guid organizationId, Guid requestId, Appointment appointment,
            CancellationToken cancellationToken)
        {
            if (appointment == null) throw new ArgumentNullException(nameof(appointment));
            if (string.IsNullOrWhiteSpace(appointment.PatientCode)
                || string.IsNullOrWhiteSpace(appointment.ExamCode))
                throw new ArgumentException("Cần có cả mã bệnh nhân và mã phiếu chỉ định trước khi tạo lịch Internet.");

            var payload = new Dictionary<string, object>
            {
                { "p_organization_id", organizationId.ToString("D") },
                { "p_request_id", requestId.ToString("D") },
                { "p_patient_code", appointment.PatientCode },
                { "p_patient_name", appointment.PatientName ?? "" },
                { "p_department", appointment.Department ?? "" },
                { "p_exam_code", appointment.ExamCode },
                { "p_service_name", appointment.ServiceName ?? "" },
                { "p_injection_status", string.IsNullOrWhiteSpace(appointment.InjectionStatus)
                    ? "Chưa xác định" : appointment.InjectionStatus },
                { "p_appointment_date", appointment.AppointmentDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) },
                { "p_shift", appointment.Shift ?? "" }
            };
            return InvokeRpcAsync("create_appointment", payload, cancellationToken);
        }

        public Task<CloudAppointmentWriteResult> RescheduleAsync(
            Guid organizationId, Guid requestId, Guid appointmentId,
            long expectedVersion, DateTime appointmentDate, string shift,
            CancellationToken cancellationToken)
        {
            var payload = new Dictionary<string, object>
            {
                { "p_organization_id", organizationId },
                { "p_request_id", requestId },
                { "p_appointment_id", appointmentId.ToString("D") },
                { "p_expected_version", expectedVersion },
                { "p_appointment_date", appointmentDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) },
                { "p_shift", shift ?? "" }
            };
            return InvokeRpcAsync("reschedule_appointment", payload, cancellationToken);
        }

        public Task<CloudAppointmentWriteResult> ReturnAsync(
            Guid organizationId, Guid requestId, Guid appointmentId,
            long expectedVersion, CancellationToken cancellationToken)
        {
            var payload = new Dictionary<string, object>
            {
                { "p_organization_id", organizationId },
                { "p_request_id", requestId },
                { "p_appointment_id", appointmentId },
                { "p_expected_version", expectedVersion }
            };
            return InvokeRpcAsync("return_appointment", payload, cancellationToken);
        }

        public Task<CloudAppointmentWriteResult> SoftDeleteAsync(
            Guid organizationId, Guid requestId, Guid appointmentId,
            long expectedVersion, CancellationToken cancellationToken)
        {
            var payload = new Dictionary<string, object>
            {
                { "p_organization_id", organizationId },
                { "p_request_id", requestId },
                { "p_appointment_id", appointmentId },
                { "p_expected_version", expectedVersion }
            };
            return InvokeRpcAsync("soft_delete_appointment", payload, cancellationToken);
        }

        public Task<CloudAppointmentWriteResult> RestoreAsync(
            Guid organizationId, Guid requestId, Guid appointmentId,
            long expectedVersion, CancellationToken cancellationToken)
        {
            var payload = new Dictionary<string, object>
            {
                { "p_organization_id", organizationId },
                { "p_request_id", requestId },
                { "p_appointment_id", appointmentId },
                { "p_expected_version", expectedVersion }
            };
            return InvokeRpcAsync("restore_appointment", payload, cancellationToken);
        }

        private async Task<CloudAppointmentWriteResult> InvokeRpcAsync(
            string functionName, Dictionary<string, object> payload,
            CancellationToken cancellationToken)
        {
            ThrowIfDisposed();
            string token = await _auth.GetValidAccessTokenAsync(cancellationToken)
                .ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(token))
                throw new InvalidOperationException("Phiên Supabase hết hạn hoặc chưa đăng nhập.");

            string body = new JavaScriptSerializer().Serialize(payload);
            using (var request = new HttpRequestMessage(
                HttpMethod.Post, _options.BuildUri("rest/v1/rpc/" + functionName)))
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                request.Content = new StringContent(body, Encoding.UTF8, "application/json");

                using (HttpResponseMessage response = await _http.SendAsync(
                    request, cancellationToken).ConfigureAwait(false))
                {
                    string responseBody = await response.Content.ReadAsStringAsync()
                        .ConfigureAwait(false);
                    if (!response.IsSuccessStatusCode)
                    {
                        // Never expose or log raw database error bodies to the UI.
                        throw new HttpRequestException(
                            "Thao tác máy chủ thất bại (HTTP " +
                            ((int)response.StatusCode).ToString(CultureInfo.InvariantCulture) + ").");
                    }

                    var values = new JavaScriptSerializer()
                        .Deserialize<Dictionary<string, object>>(responseBody);
                    if (values == null)
                        throw new InvalidOperationException("Máy chủ trả về kết quả không hợp lệ.");

                    return ParseResult(values);
                }
            }
        }

        private static CloudAppointmentWriteResult ParseResult(
            Dictionary<string, object> values)
        {
            return new CloudAppointmentWriteResult
            {
                Result = ReadString(values, "result"),
                AppointmentId = ReadString(values, "id"),
                RowVersion = ReadLong(values, "row_version"),
                Status = ReadString(values, "status"),
                PatientCode = ReadString(values, "patient_code"),
                PatientName = ReadString(values, "patient_name"),
                ExamCode = ReadString(values, "exam_code"),
                ServiceName = ReadString(values, "service_name"),
                InjectionStatus = ReadString(values, "injection_status"),
                AppointmentDate = ReadString(values, "appointment_date"),
                Shift = ReadString(values, "shift"),
                ReturnedAt = ReadString(values, "returned_at"),
                DeletedAt = ReadString(values, "deleted_at")
            };
        }

        private static string ReadString(Dictionary<string, object> values, string key)
        {
            object value;
            return values.TryGetValue(key, out value) && value != null
                ? Convert.ToString(value, CultureInfo.InvariantCulture) : null;
        }

        private static long ReadLong(Dictionary<string, object> values, string key)
        {
            object value;
            long result;
            return values.TryGetValue(key, out value)
                && long.TryParse(Convert.ToString(value, CultureInfo.InvariantCulture),
                    NumberStyles.Integer, CultureInfo.InvariantCulture, out result)
                ? result : 0L;
        }

        private void ThrowIfDisposed()
        {
            if (_disposed) throw new ObjectDisposedException(nameof(SupabaseAppointmentClient));
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _http.Dispose();
        }
    }
}
