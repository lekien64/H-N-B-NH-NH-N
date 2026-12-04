using System;
using System.Collections.Generic;
using System.Data.SQLite;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace PatientAppointmentManager.Cloud
{
    public sealed class LegacyAppointmentRow
    {
        public long LegacyLocalId { get; set; }
        public string PatientCode { get; set; }
        public string PatientName { get; set; }
        public string Department { get; set; }
        public string ExamCode { get; set; }
        public string ServiceName { get; set; }
        public string InjectionStatus { get; set; }
        public string AppointmentDate { get; set; }
        public string Shift { get; set; }
        public string Status { get; set; }
        public string CreatedAt { get; set; }
        public string ReturnedAt { get; set; }
        public string ValidationError { get; set; }
    }

    public sealed class LegacyImportPreview
    {
        public string SourceFingerprint { get; set; }
        public int Total { get; set; }
        public int Valid { get; set; }
        public int Invalid { get; set; }
        public IList<LegacyAppointmentRow> Rows { get; set; }
    }

    public sealed class LegacyImportResult
    {
        public int Inserted { get; set; }
        public int AlreadyImported { get; set; }
        public int DuplicateConflicts { get; set; }
        public int Invalid { get; set; }
        public int Batches { get; set; }
    }

    public sealed class LegacySqliteImportService
    {
        private readonly SupabaseOptions _options;
        private readonly SupabaseAuthClient _auth;
        private static readonly JavaScriptSerializer Serializer = new JavaScriptSerializer
        {
            MaxJsonLength = 16 * 1024 * 1024
        };

        public LegacySqliteImportService(SupabaseOptions options, SupabaseAuthClient auth)
        {
            _options = options ?? throw new ArgumentNullException(nameof(options));
            _auth = auth ?? throw new ArgumentNullException(nameof(auth));
        }

        public static LegacyImportPreview Inspect(string path)
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
                throw new FileNotFoundException("Không tìm thấy tệp cơ sở dữ liệu lịch cũ.");

            string fingerprint;
            using (var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            using (var sha = SHA256.Create())
                fingerprint = BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", "").ToLowerInvariant();

            var rows = new List<LegacyAppointmentRow>();
            string connectionString = new SQLiteConnectionStringBuilder
            {
                DataSource = path,
                Version = 3,
                ReadOnly = true,
                FailIfMissing = true
            }.ToString();

            using (var connection = new SQLiteConnection(connectionString))
            {
                connection.Open();
                using (var command = connection.CreateCommand())
                {
                    command.CommandText = @"SELECT Id, PatientCode, PatientName, Department, ExamCode,
ServiceName, InjectionStatus, AppointmentDate, Shift, Status, CreatedAt, ReturnedAt
FROM Appointments ORDER BY Id";
                    using (var reader = command.ExecuteReader())
                    {
                        while (reader.Read())
                        {
                            var row = new LegacyAppointmentRow
                            {
                                LegacyLocalId = ReadLong(reader, "Id"),
                                PatientCode = ReadText(reader, "PatientCode"),
                                PatientName = ReadText(reader, "PatientName"),
                                Department = ReadText(reader, "Department"),
                                ExamCode = ReadText(reader, "ExamCode"),
                                ServiceName = ReadText(reader, "ServiceName"),
                                InjectionStatus = ReadText(reader, "InjectionStatus"),
                                Shift = ReadText(reader, "Shift"),
                                Status = ReadText(reader, "Status"),
                                CreatedAt = NormalizeTimestamp(ReadText(reader, "CreatedAt")),
                                ReturnedAt = NormalizeOptionalTimestamp(ReadText(reader, "ReturnedAt"))
                            };

                            DateTime appointmentDate;
                            string rawDate = ReadText(reader, "AppointmentDate");
                            if (DateTime.TryParse(rawDate, CultureInfo.InvariantCulture,
                                DateTimeStyles.AllowWhiteSpaces, out appointmentDate))
                                row.AppointmentDate = appointmentDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                            else
                                row.ValidationError = "Ngày hẹn không hợp lệ";

                            if (row.LegacyLocalId <= 0)
                                row.ValidationError = "ID lịch cũ không hợp lệ";
                            else if (string.IsNullOrWhiteSpace(row.PatientCode) || string.IsNullOrWhiteSpace(row.ExamCode))
                                row.ValidationError = "Thiếu mã bệnh nhân hoặc mã phiếu chỉ định";
                            else if (row.AppointmentDate == null)
                                row.ValidationError = "Ngày hẹn không hợp lệ";
                            else if (row.Status != "Đã hẹn" && row.Status != "Đã trả lịch" && row.Status != "Đã trả hẹn")
                                row.ValidationError = "Trạng thái lịch không được hỗ trợ";

                            rows.Add(row);
                        }
                    }
                }
            }

            int invalid = 0;
            foreach (var row in rows)
                if (!string.IsNullOrEmpty(row.ValidationError)) invalid++;

            return new LegacyImportPreview
            {
                SourceFingerprint = fingerprint,
                Total = rows.Count,
                Valid = rows.Count - invalid,
                Invalid = invalid,
                Rows = rows
            };
        }

        public async Task<LegacyImportResult> ImportAsync(
            string organizationId, string sourceLabel, LegacyImportPreview preview,
            IProgress<int> progress, CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(organizationId))
                throw new InvalidOperationException("Chưa chọn tổ chức.");
            if (preview == null || preview.Rows == null || preview.Rows.Count == 0)
                throw new InvalidOperationException("Không có dữ liệu để nhập.");

            string token = await _auth.GetValidAccessTokenAsync(cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(token))
                throw new InvalidOperationException("Phiên đăng nhập máy chủ đã hết hạn.");

            var result = new LegacyImportResult();
            const int batchSize = 100;
            using (var http = new HttpClient())
            {
                http.Timeout = TimeSpan.FromSeconds(90);
                http.DefaultRequestHeaders.TryAddWithoutValidation("apikey", _options.PublishableKey);
                for (int offset = 0; offset < preview.Rows.Count; offset += batchSize)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var batch = new List<Dictionary<string, object>>();
                    int end = Math.Min(offset + batchSize, preview.Rows.Count);
                    for (int i = offset; i < end; i++)
                    {
                        var row = preview.Rows[i];
                        if (!string.IsNullOrEmpty(row.ValidationError))
                            continue;
                        batch.Add(new Dictionary<string, object>
                        {
                            { "legacy_local_id", row.LegacyLocalId },
                            { "patient_code", row.PatientCode ?? "" },
                            { "patient_name", row.PatientName ?? "" },
                            { "department", row.Department ?? "" },
                            { "exam_code", row.ExamCode ?? "" },
                            { "service_name", row.ServiceName ?? "" },
                            { "injection_status", string.IsNullOrWhiteSpace(row.InjectionStatus) ? "Chưa xác định" : row.InjectionStatus },
                            { "appointment_date", row.AppointmentDate },
                            { "shift", row.Shift ?? "" },
                            { "status", row.Status ?? "Đã hẹn" },
                            { "created_at", row.CreatedAt },
                            { "returned_at", row.ReturnedAt }
                        });
                    }

                    if (batch.Count > 0)
                    {
                        var payload = new Dictionary<string, object>
                        {
                            { "p_organization_id", organizationId },
                            { "p_source_fingerprint", preview.SourceFingerprint },
                            { "p_source_label", Path.GetFileName(sourceLabel ?? "SQLite legacy") },
                            { "p_rows", batch }
                        };
                        string body = Serializer.Serialize(payload);
                        using (var request = new HttpRequestMessage(HttpMethod.Post,
                            _options.BuildUri("rest/v1/rpc/import_legacy_appointments")))
                        {
                            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                            request.Content = new StringContent(body, Encoding.UTF8, "application/json");
                            using (var response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false))
                            {
                                if (!response.IsSuccessStatusCode)
                                    throw new HttpRequestException("Nhập dữ liệu thất bại (HTTP " +
                                        ((int)response.StatusCode).ToString(CultureInfo.InvariantCulture) +
                                        "). Kiểm tra migration 007, quyền admin và kết nối rồi thử tiếp.");
                                string responseBody = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                                var values = Serializer.Deserialize<Dictionary<string, object>>(responseBody);
                                if (values == null) throw new InvalidOperationException("Máy chủ trả kết quả nhập không hợp lệ.");
                                result.Inserted += ReadInt(values, "inserted");
                                result.AlreadyImported += ReadInt(values, "already_imported");
                                result.DuplicateConflicts += ReadInt(values, "duplicate_conflicts");
                                result.Invalid += ReadInt(values, "invalid");
                                result.Batches++;
                            }
                        }
                    }
                    progress?.Report(end);
                }
            }

            result.Invalid += preview.Invalid;
            return result;
        }

        private static string ReadText(SQLiteDataReader reader, string name)
        {
            int index = reader.GetOrdinal(name);
            return reader.IsDBNull(index) ? "" : Convert.ToString(reader.GetValue(index), CultureInfo.InvariantCulture);
        }

        private static long ReadLong(SQLiteDataReader reader, string name)
        {
            long value;
            return long.TryParse(ReadText(reader, name), NumberStyles.Integer,
                CultureInfo.InvariantCulture, out value) ? value : 0;
        }

        private static string NormalizeTimestamp(string value)
        {
            DateTime parsed;
            return DateTime.TryParse(value, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeLocal, out parsed)
                ? parsed.ToUniversalTime().ToString("o", CultureInfo.InvariantCulture)
                : DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture);
        }

        private static string NormalizeOptionalTimestamp(string value)
        {
            if (string.IsNullOrWhiteSpace(value)) return null;
            DateTime parsed;
            return DateTime.TryParse(value, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeLocal, out parsed)
                ? parsed.ToUniversalTime().ToString("o", CultureInfo.InvariantCulture) : null;
        }

        private static int ReadInt(Dictionary<string, object> values, string key)
        {
            object value;
            int result;
            return values.TryGetValue(key, out value) &&
                int.TryParse(Convert.ToString(value, CultureInfo.InvariantCulture),
                    NumberStyles.Integer, CultureInfo.InvariantCulture, out result) ? result : 0;
        }
    }
}