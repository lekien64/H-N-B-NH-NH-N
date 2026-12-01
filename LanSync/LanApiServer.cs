using System;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using PatientAppointmentManager.Data;

namespace PatientAppointmentManager.LanSync
{
    /// <summary>
    /// First-stage LAN API host for the central machine.
    /// HTTPS listener only. No database file is exposed over SMB.
    /// Mutating routes are intentionally not enabled until row-versioning,
    /// idempotency and role enforcement are implemented and tested.
    /// </summary>
    public sealed class LanApiServer : IDisposable
    {
        private readonly HttpListener _listener = new HttpListener();
        private readonly LanServerOptions _options;
        private readonly JavaScriptSerializer _json = new JavaScriptSerializer();
        private CancellationTokenSource _stop;

        public bool IsRunning { get; private set; }

        public LanApiServer(LanServerOptions options)
        {
            if (options == null) throw new ArgumentNullException(nameof(options));
            if (!options.IsValid())
                throw new ArgumentException("Cấu hình LAN không hợp lệ. Máy chủ bắt buộc dùng HTTPS, token và vai trò hợp lệ.", nameof(options));

            _options = options;
            _listener.Prefixes.Add(options.HttpsPrefix);
            _json.MaxJsonLength = 4 * 1024 * 1024;
            _json.RecursionLimit = 32;
        }

        public void Start()
        {
            if (IsRunning) return;
            _listener.Start();
            _stop = new CancellationTokenSource();
            IsRunning = true;
            Task.Run(() => ListenLoopAsync(_stop.Token));
        }

        public void Stop()
        {
            if (!IsRunning) return;
            IsRunning = false;
            try { _stop.Cancel(); } catch { }
            try { _listener.Stop(); } catch { }
            try { _stop.Dispose(); } catch { }
            _stop = null;
        }

        private async Task ListenLoopAsync(CancellationToken cancellationToken)
        {
            while (!cancellationToken.IsCancellationRequested && _listener.IsListening)
            {
                HttpListenerContext context;
                try { context = await _listener.GetContextAsync().ConfigureAwait(false); }
                catch (HttpListenerException) { break; }
                catch (ObjectDisposedException) { break; }

                // Each request is isolated so a malformed client cannot stop the listener.
                Task.Run(() => HandleRequest(context));
            }
        }

        private void HandleRequest(HttpListenerContext context)
        {
            try
            {
                if (!IsAuthorized(context.Request))
                {
                    WriteJson(context.Response, 401, new { error = "unauthorized" });
                    return;
                }

                string path = (context.Request.Url.AbsolutePath ?? "").TrimEnd('/');
                string apiBase = new Uri(_options.HttpsPrefix).AbsolutePath.TrimEnd('/');
                string healthPath = apiBase + "/health";
                string appointmentsPath = apiBase + "/appointments";

                if (string.Equals(path, healthPath, StringComparison.OrdinalIgnoreCase)
                    && context.Request.HttpMethod == "GET")
                {
                    WriteJson(context.Response, 200, new
                    {
                        status = "ok",
                        apiVersion = 1,
                        serverTime = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture)
                    });
                    return;
                }

                if (string.Equals(path, appointmentsPath, StringComparison.OrdinalIgnoreCase)
                    && context.Request.HttpMethod == "GET")
                {
                    if (_options.Role != "scheduler" && _options.Role != "returner" && _options.Role != "admin")
                    {
                        WriteJson(context.Response, 403, new { error = "forbidden" });
                        return;
                    }

                    DateTime from;
                    DateTime to;
                    if (!TryReadDate(context.Request.QueryString["from"], DateTime.Today.AddDays(-30), out from)
                        || !TryReadDate(context.Request.QueryString["to"], DateTime.Today.AddDays(90), out to))
                    {
                        WriteJson(context.Response, 400, new { error = "invalid_date_format", expected = "yyyy-MM-dd" });
                        return;
                    }

                    if (to < from || (to - from).TotalDays > 366)
                    {
                        WriteJson(context.Response, 400, new { error = "invalid_date_range" });
                        return;
                    }

                    string shift = context.Request.QueryString["shift"] ?? "Cả ngày";
                    string status = context.Request.QueryString["status"] ?? "active";
                    string injection = context.Request.QueryString["injection"] ?? "Tất cả";
                    bool includeReturned = string.Equals(status, "all", StringComparison.OrdinalIgnoreCase);

                    DataTable table = Database.GetAppointments(from, to, shift, includeReturned, injection);
                    var rows = new List<Dictionary<string, object>>();
                    foreach (DataRow row in table.Rows)
                    {
                        var item = new Dictionary<string, object>();
                        foreach (DataColumn column in table.Columns)
                        {
                            if (column.ColumnName == "AppointmentDateSort" || column.ColumnName == "InjectionSort" || column.ColumnName == "CreatedAtSort")
                                continue;
                            item[column.ColumnName] = row[column] == DBNull.Value ? null : row[column];
                        }
                        rows.Add(item);
                    }

                    WriteJson(context.Response, 200, new
                    {
                        count = rows.Count,
                        serverTime = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture),
                        appointments = rows
                    });
                    return;
                }

                // Do not silently accept write operations before concurrency controls exist.
                if (context.Request.HttpMethod == "POST" || context.Request.HttpMethod == "PUT" || context.Request.HttpMethod == "DELETE")
                {
                    WriteJson(context.Response, 501, new { error = "write_api_not_enabled", message = "API ghi dữ liệu chưa được bật ở giai đoạn này." });
                    return;
                }

                WriteJson(context.Response, 404, new { error = "not_found" });
            }
            catch (Exception)
            {
                // Never return exception details or patient data to remote clients.
                try { WriteJson(context.Response, 500, new { error = "server_error" }); } catch { }
            }
        }

        private bool IsAuthorized(HttpListenerRequest request)
        {
            string value = request.Headers["Authorization"] ?? "";
            const string prefix = "Bearer ";
            if (!value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return false;
            string supplied = value.Substring(prefix.Length).Trim();
            return FixedTimeEquals(supplied, _options.ProtectedToken);
        }

        private static bool FixedTimeEquals(string left, string right)
        {
            if (left == null || right == null) return false;
            byte[] a = Encoding.UTF8.GetBytes(left);
            byte[] b = Encoding.UTF8.GetBytes(right);
            int diff = a.Length ^ b.Length;
            int length = Math.Min(a.Length, b.Length);
            for (int i = 0; i < length; i++) diff |= a[i] ^ b[i];
            return diff == 0;
        }

        private static bool TryReadDate(string value, DateTime fallback, out DateTime result)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                result = fallback.Date;
                return true;
            }

            DateTime parsed;
            if (!DateTime.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out parsed))
            {
                result = DateTime.MinValue;
                return false;
            }

            result = parsed.Date;
            return true;
        }

        private void WriteJson(HttpListenerResponse response, int statusCode, object value)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(_json.Serialize(value));
            response.StatusCode = statusCode;
            response.ContentType = "application/json; charset=utf-8";
            response.ContentEncoding = Encoding.UTF8;
            response.ContentLength64 = bytes.Length;
            response.Headers["Cache-Control"] = "no-store";
            using (var output = response.OutputStream)
                output.Write(bytes, 0, bytes.Length);
        }

        public void Dispose()
        {
            Stop();
            _listener.Close();
        }
    }
}
