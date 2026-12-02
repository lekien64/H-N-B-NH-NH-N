using System;
using System.Collections.Generic;
using System.Data;
using System.Data.SQLite;
using System.Globalization;
using System.IO;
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
    /// HTTP listener for isolated LAN testing only. No database file is exposed over SMB.
    /// Mutating routes are intentionally not enabled until row-versioning,
    /// idempotency and role enforcement are implemented and tested.
    /// </summary>
    public sealed class LanApiServer : IDisposable
    {
        private readonly HttpListener _listener = new HttpListener();
        private readonly LanServerOptions _options;
        private readonly SyncClientRegistry _clientRegistry;
        private readonly bool _writeApiEnabled;
        private readonly SyncOperationProcessor _operationProcessor;
        private readonly JavaScriptSerializer _json = new JavaScriptSerializer();
        private CancellationTokenSource _stop;

        public bool IsRunning { get; private set; }

        public LanApiServer(LanServerOptions options)
        {
            if (options == null) throw new ArgumentNullException(nameof(options));
            if (!options.IsValid())
                throw new ArgumentException("Cấu hình LAN không hợp lệ. Máy chủ cần HTTP prefix, token và vai trò hợp lệ.", nameof(options));

            _options = options;
            _listener.Prefixes.Add(options.HttpPrefix);
            _json.MaxJsonLength = 16 * 1024 * 1024;
            _json.RecursionLimit = 32;
        }

        /// <summary>
        /// Per-client authentication mode. All registered clients have equal read permissions.
        /// Write endpoints remain disabled until atomic server-side operation processing is complete.
        /// </summary>
        public LanApiServer(string httpPrefix, SyncClientRegistry clientRegistry, bool enableWriteApi = false)
        {
            Uri uri;
            if (string.IsNullOrWhiteSpace(httpPrefix)
                || !Uri.TryCreate(httpPrefix, UriKind.Absolute, out uri)
                || uri.Scheme != Uri.UriSchemeHttp
                || uri.IsLoopback
                || !httpPrefix.EndsWith("/", StringComparison.Ordinal))
                throw new ArgumentException("Máy chủ LAN cần HTTP prefix hợp lệ.", nameof(httpPrefix));
            if (clientRegistry == null) throw new ArgumentNullException(nameof(clientRegistry));

            _options = new LanServerOptions { HttpPrefix = httpPrefix };
            _clientRegistry = clientRegistry;
            _writeApiEnabled = enableWriteApi;
            if (_writeApiEnabled)
            {
                // Database.Initialize() must have completed before starting the listener.
                string folder = System.IO.Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "PatientAppointmentManager");
                string databasePath = System.IO.Path.Combine(folder, "appointments.db");
                _operationProcessor = new SyncOperationProcessor(
                    "Data Source=" + databasePath + ";Version=3;");
            }
            _listener.Prefixes.Add(httpPrefix);
            // Bootstrap responses are capped at 12 MiB; allow serializer headroom for that cap.
            _json.MaxJsonLength = 16 * 1024 * 1024;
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
                string authenticatedClientId = AuthenticateClient(context.Request);
                if (authenticatedClientId == null)
                {
                    WriteJson(context.Response, 401, new { error = "unauthorized" });
                    return;
                }

                string path = (context.Request.Url.AbsolutePath ?? "").TrimEnd('/');
                string apiBase = new Uri(_options.HttpPrefix).AbsolutePath.TrimEnd('/');
                string healthPath = apiBase + "/health";
                string appointmentsPath = apiBase + "/appointments";

                // Isolated smoke-host mode exposes only the authenticated health endpoint.
                // It must never read the live appointment database.
                if (_options.HealthOnly)
                {
                    if (string.Equals(path, healthPath, StringComparison.OrdinalIgnoreCase)
                        && context.Request.HttpMethod == "GET")
                    {
                        WriteJson(context.Response, 200, new
                        {
                            status = "ok",
                            apiVersion = 1,
                            serverTime = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture)
                        });
                    }
                    else
                    {
                        WriteJson(context.Response, 404, new { error = "not_found" });
                    }
                    return;
                }

                string bootstrapPath = apiBase + "/sync/bootstrap";
                if (string.Equals(path, bootstrapPath, StringComparison.OrdinalIgnoreCase)
                    && context.Request.HttpMethod == "GET")
                {
                    if (_clientRegistry == null)
                    {
                        WriteJson(context.Response, 403, new { error = "per_client_auth_required" });
                        return;
                    }

                    // A single bounded snapshot is intentional for the first safe bootstrap stage.
                    // Watermark and rows are read in one SQLite transaction; if it exceeds the
                    // response cap, fail closed rather than returning a partial snapshot.
                    var appointments = new List<Dictionary<string, object>>();
                    var tombstones = new List<Dictionary<string, object>>();
                    long watermark;
                    string folder = System.IO.Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                        "PatientAppointmentManager");
                    string databasePath = System.IO.Path.Combine(folder, "appointments.db");
                    using (var connection = new SQLiteConnection("Data Source=" + databasePath + ";Version=3;"))
                    {
                        connection.Open();
                        using (var transaction = connection.BeginTransaction(IsolationLevel.Serializable))
                        {
                            using (var command = connection.CreateCommand())
                            {
                                command.Transaction = transaction;
                                command.CommandText = "SELECT COALESCE(MAX(Sequence),0) FROM SyncChanges";
                                watermark = Convert.ToInt64(command.ExecuteScalar());
                            }

                            using (var command = connection.CreateCommand())
                            {
                                command.Transaction = transaction;
                                command.CommandText = @"SELECT SyncId,RowVersion,PatientCode,PatientName,Department,
ExamCode,ServiceName,InjectionStatus,AppointmentDate,Shift,Status,CreatedAt,ReturnedAt
FROM Appointments ORDER BY SyncId";
                                using (var reader = command.ExecuteReader())
                                {
                                    while (reader.Read())
                                    {
                                        var item = new Dictionary<string, object>();
                                        for (int i = 0; i < reader.FieldCount; i++)
                                            item[reader.GetName(i)] = reader.IsDBNull(i) ? null : reader.GetValue(i);
                                        appointments.Add(item);
                                        if (appointments.Count > 100000)
                                            throw new BootstrapSnapshotTooLargeException();
                                    }
                                }
                            }

                            using (var command = connection.CreateCommand())
                            {
                                command.Transaction = transaction;
                                command.CommandText = @"SELECT SyncId,DeletedAtUtc,RowVersion,DeletedByClientId
FROM SyncTombstones ORDER BY SyncId";
                                using (var reader = command.ExecuteReader())
                                {
                                    while (reader.Read())
                                    {
                                        var item = new Dictionary<string, object>();
                                        for (int i = 0; i < reader.FieldCount; i++)
                                            item[reader.GetName(i)] = reader.IsDBNull(i) ? null : reader.GetValue(i);
                                        tombstones.Add(item);
                                        if (tombstones.Count > 100000)
                                            throw new BootstrapSnapshotTooLargeException();
                                    }
                                }
                            }

                            var snapshot = new Dictionary<string, object>
                            {
                                { "snapshotId", Guid.NewGuid().ToString("D") },
                                { "schemaVersion", 1 },
                                { "watermark", watermark },
                                { "generatedAtUtc", DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture) },
                                { "appointmentCount", appointments.Count },
                                { "tombstoneCount", tombstones.Count },
                                { "appointments", appointments },
                                { "tombstones", tombstones }
                            };
                            string json = _json.Serialize(snapshot);
                            if (Encoding.UTF8.GetByteCount(json) > 12 * 1024 * 1024)
                            {
                                transaction.Rollback();
                                WriteJson(context.Response, 413, new {
                                    error = "bootstrap_snapshot_too_large",
                                    maximumBytes = 12 * 1024 * 1024,
                                    message = "Snapshot vượt giới hạn an toàn; chưa có dữ liệu nào được gửi."
                                });
                                return;
                            }
                            transaction.Commit();
                            WriteRawJson(context.Response, 200, json);
                            return;
                        }
                    }
                }

                string changesPath = apiBase + "/sync/changes";
                if (string.Equals(path, changesPath, StringComparison.OrdinalIgnoreCase)
                    && context.Request.HttpMethod == "GET")
                {
                    if (_clientRegistry == null)
                    {
                        WriteJson(context.Response, 403, new { error = "per_client_auth_required" });
                        return;
                    }

                    long after;
                    int limit;
                    if (!long.TryParse(context.Request.QueryString["after"] ?? "0",
                        NumberStyles.None, CultureInfo.InvariantCulture, out after) || after < 0)
                    {
                        WriteJson(context.Response, 400, new { error = "invalid_cursor" });
                        return;
                    }
                    if (!int.TryParse(context.Request.QueryString["limit"] ?? "200",
                        NumberStyles.None, CultureInfo.InvariantCulture, out limit) || limit < 1 || limit > 500)
                    {
                        WriteJson(context.Response, 400, new { error = "invalid_limit", minimum = 1, maximum = 500 });
                        return;
                    }

                    var changes = new List<Dictionary<string, object>>();
                    string folder = System.IO.Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                        "PatientAppointmentManager");
                    string databasePath = System.IO.Path.Combine(folder, "appointments.db");
                    using (var connection = new SQLiteConnection("Data Source=" + databasePath + ";Version=3;"))
                    using (var command = connection.CreateCommand())
                    {
                        connection.Open();
                        command.CommandText = @"SELECT Sequence,SyncId,ChangeType,RowVersion,SnapshotJson,ChangedAtUtc
FROM SyncChanges WHERE Sequence>@after ORDER BY Sequence LIMIT @limit";
                        command.Parameters.AddWithValue("@after", after);
                        command.Parameters.AddWithValue("@limit", limit);
                        using (var reader = command.ExecuteReader())
                        {
                            while (reader.Read())
                            {
                                var item = new Dictionary<string, object>();
                                item["sequence"] = Convert.ToInt64(reader["Sequence"]);
                                item["syncId"] = Convert.ToString(reader["SyncId"]);
                                item["changeType"] = Convert.ToString(reader["ChangeType"]);
                                item["rowVersion"] = Convert.ToInt64(reader["RowVersion"]);
                                item["snapshot"] = Convert.ToString(reader["SnapshotJson"]);
                                item["changedAtUtc"] = Convert.ToString(reader["ChangedAtUtc"]);
                                changes.Add(item);
                            }
                        }
                    }
                    long nextCursor = changes.Count == 0 ? after : Convert.ToInt64(changes[changes.Count - 1]["sequence"]);
                    WriteJson(context.Response, 200, new {
                        changes = changes, nextCursor = nextCursor, hasMore = changes.Count == limit
                    });
                    return;
                }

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
                    // Per-client registry mode deliberately gives every paired workstation
                    // equal appointment-read permissions. Legacy mode retains its old role check.
                    if (_clientRegistry == null
                        && _options.Role != "scheduler" && _options.Role != "returner" && _options.Role != "admin")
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


                string operationsPath = apiBase + "/sync/operations";
                if (string.Equals(path, operationsPath, StringComparison.OrdinalIgnoreCase)
                    && context.Request.HttpMethod == "POST")
                {
                    if (!_writeApiEnabled || _clientRegistry == null || _operationProcessor == null)
                    {
                        WriteJson(context.Response, 503, new { error = "write_api_disabled" });
                        return;
                    }

                    if (context.Request.ContentLength64 > 256 * 1024)
                    {
                        WriteJson(context.Response, 413, new { error = "request_too_large" });
                        return;
                    }

                    string rawBody;
                    try { rawBody = ReadBoundedUtf8Body(context.Request.InputStream, 256 * 1024); }
                    catch (InvalidDataException)
                    {
                        WriteJson(context.Response, 413, new { error = "request_too_large" });
                        return;
                    }
                    catch (DecoderFallbackException)
                    {
                        WriteJson(context.Response, 400, new { error = "invalid_utf8" });
                        return;
                    }

                    SyncOperationRequest operation;
                    try
                    {
                        operation = SyncOperationRequest.ParseAndValidate(
                            rawBody, context.Request.Headers["Idempotency-Key"], authenticatedClientId);
                    }
                    catch (UnauthorizedAccessException)
                    {
                        WriteJson(context.Response, 403, new { error = "client_identity_mismatch" });
                        return;
                    }
                    catch (InvalidDataException)
                    {
                        WriteJson(context.Response, 400, new { error = "invalid_operation_request" });
                        return;
                    }

                    try
                    {
                        SyncOperationResult result = _operationProcessor.Apply(operation, authenticatedClientId);
                        WriteRawJson(context.Response, 200, result.ResponseJson);
                        return;
                    }
                    catch (SyncOperationConflictException)
                    {
                        WriteJson(context.Response, 409, new { error = "sync_conflict" });
                        return;
                    }
                    catch (UnauthorizedAccessException)
                    {
                        WriteJson(context.Response, 403, new { error = "forbidden" });
                        return;
                    }
                }

                // Do not silently accept write operations before concurrency controls exist.
                if (context.Request.HttpMethod == "POST" || context.Request.HttpMethod == "PUT" || context.Request.HttpMethod == "DELETE")
                {
                    WriteJson(context.Response, 501, new { error = "write_api_not_enabled", message = "API ghi dữ liệu chưa được bật ở giai đoạn này." });
                    return;
                }

                WriteJson(context.Response, 404, new { error = "not_found" });
            }
            catch (BootstrapSnapshotTooLargeException)
            {
                try
                {
                    WriteJson(context.Response, 413, new {
                        error = "bootstrap_snapshot_too_large",
                        maximumRecordsPerCollection = 100000,
                        message = "Snapshot vượt giới hạn số bản ghi; chưa có dữ liệu nào được gửi."
                    });
                }
                catch { }
            }
            catch (Exception)
            {
                // Never return exception details or patient data to remote clients.
                try { WriteJson(context.Response, 500, new { error = "server_error" }); } catch { }
            }
        }

        private sealed class BootstrapSnapshotTooLargeException : Exception
        {
        }

        private string AuthenticateClient(HttpListenerRequest request)
        {
            string value = request.Headers["Authorization"] ?? "";
            const string prefix = "Bearer ";
            if (!value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return null;
            string supplied = value.Substring(prefix.Length).Trim();

            if (_clientRegistry != null)
                return _clientRegistry.Authenticate(supplied);

            return FixedTimeEquals(supplied, _options.ProtectedToken)
                ? _options.ClientId
                : null;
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


        private static string ReadBoundedUtf8Body(Stream input, int maximumBytes)
        {
            using (var buffer = new MemoryStream())
            {
                byte[] chunk = new byte[8192];
                int read;
                while ((read = input.Read(chunk, 0, chunk.Length)) > 0)
                {
                    if (buffer.Length + read > maximumBytes)
                        throw new InvalidDataException("Request body exceeds the configured limit.");
                    buffer.Write(chunk, 0, read);
                }
                return new UTF8Encoding(false, true).GetString(buffer.ToArray());
            }
        }

        private void WriteRawJson(HttpListenerResponse response, int statusCode, string json)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(json ?? "{}");
            response.StatusCode = statusCode;
            response.ContentType = "application/json; charset=utf-8";
            response.ContentEncoding = Encoding.UTF8;
            response.ContentLength64 = bytes.Length;
            response.Headers["Cache-Control"] = "no-store";
            using (var output = response.OutputStream)
                output.Write(bytes, 0, bytes.Length);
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
