using System;
using System.Collections.Generic;
using System.Net.WebSockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace PatientAppointmentManager.Cloud
{
    /// <summary>
    /// Minimal Supabase Realtime v1 WebSocket client.
    /// Change payloads are treated only as invalidation signals; callers must
    /// fetch a fresh authoritative snapshot before updating the local cache.
    /// </summary>
    public sealed class SupabaseRealtimeSubscription : IDisposable
    {
        private readonly SupabaseOptions _options;
        private readonly SupabaseAuthClient _auth;
        private readonly string _organizationId;
        private readonly Action _onAppointmentsChanged;
        private readonly Action<string> _onStatusChanged;
        private readonly JavaScriptSerializer _serializer = new JavaScriptSerializer();
        private readonly SemaphoreSlim _sendLock = new SemaphoreSlim(1, 1);
        private long _messageRef;
        private bool _disposed;

        public SupabaseRealtimeSubscription(
            SupabaseOptions options,
            SupabaseAuthClient auth,
            string organizationId,
            Action onAppointmentsChanged,
            Action<string> onStatusChanged)
        {
            _options = options ?? throw new ArgumentNullException(nameof(options));
            _auth = auth ?? throw new ArgumentNullException(nameof(auth));
            if (string.IsNullOrWhiteSpace(organizationId))
                throw new ArgumentException("Chưa chọn tổ chức.", nameof(organizationId));

            Guid parsed;
            if (!Guid.TryParse(organizationId, out parsed) || parsed == Guid.Empty)
                throw new ArgumentException("Mã tổ chức không hợp lệ.", nameof(organizationId));

            _organizationId = parsed.ToString("D");
            _onAppointmentsChanged = onAppointmentsChanged;
            _onStatusChanged = onStatusChanged;
        }

        public async Task RunAsync(CancellationToken cancellationToken)
        {
            int[] retrySeconds = { 1, 2, 5, 10 };
            int retryIndex = 0;

            while (!cancellationToken.IsCancellationRequested)
            {
                try
                {
                    string token = await _auth.GetValidAccessTokenAsync(cancellationToken)
                        .ConfigureAwait(false);
                    if (string.IsNullOrWhiteSpace(token))
                        throw new InvalidOperationException("Phiên đăng nhập hết hạn. Hãy đăng nhập lại.");

                    using (var socket = new ClientWebSocket())
                    {
                        socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
                        Uri endpoint = BuildWebSocketUri();
                        await socket.ConnectAsync(endpoint, cancellationToken).ConfigureAwait(false);

                        await SendAsync(socket, new Dictionary<string, object>
                        {
                            { "topic", "realtime:appointments:" + _organizationId },
                            { "event", "phx_join" },
                            { "payload", new Dictionary<string, object>
                                {
                                    { "config", new Dictionary<string, object>
                                        {
                                            { "private", false },
                                            { "broadcast", new Dictionary<string, object> { { "ack", false }, { "self", false } } },
                                            { "presence", new Dictionary<string, object> { { "enabled", false } } },
                                            { "postgres_changes", new object[]
                                                {
                                                    new Dictionary<string, object>
                                                    {
                                                        { "event", "*" },
                                                        { "schema", "public" },
                                                        { "table", "appointments" },
                                                        { "filter", "organization_id=eq." + _organizationId }
                                                    }
                                                }
                                            }
                                        }
                                    },
                                    { "access_token", token }
                                }
                            },
                            { "ref", NextRef() },
                            { "join_ref", "1" }
                        }, cancellationToken).ConfigureAwait(false);

                        NotifyStatus("Đã kết nối Realtime, đang đăng ký nhận thay đổi...");
                        retryIndex = 0;

                        using (var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
                        {
                            Task receive = ReceiveLoopAsync(socket, linked.Token);
                            Task heartbeat = HeartbeatLoopAsync(socket, linked.Token);
                            Task completed = await Task.WhenAny(receive, heartbeat).ConfigureAwait(false);
                            linked.Cancel();
                            try { await completed.ConfigureAwait(false); } catch { }
                            try { await Task.WhenAll(receive, heartbeat).ConfigureAwait(false); } catch { }
                            cancellationToken.ThrowIfCancellationRequested();
                            throw new WebSocketException("Kết nối Realtime đã đóng.");
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    if (cancellationToken.IsCancellationRequested) break;
                    NotifyStatus("Kết nối Realtime bị gián đoạn, đang kết nối lại...");
                }
                catch (Exception ex)
                {
                    // Chỉ hiển thị loại lỗi và mã hệ thống; tuyệt đối không ghi URL,
                    // publishable key, access token hoặc dữ liệu bệnh nhân.
                    string diagnostic = ex.GetType().Name + ", HRESULT 0x" +
                        ex.HResult.ToString("X8", System.Globalization.CultureInfo.InvariantCulture);
                    var webSocketError = ex as WebSocketException;
                    if (webSocketError != null)
                        diagnostic += ", WebSocket " + webSocketError.WebSocketErrorCode.ToString();

                    if (ex.InnerException != null)
                        diagnostic += ", Inner " + ex.InnerException.GetType().Name +
                            " (HRESULT 0x" + ex.InnerException.HResult.ToString(
                                "X8", System.Globalization.CultureInfo.InvariantCulture) + ")";

                    NotifyStatus("Realtime chưa kết nối (" + diagnostic +
                        "). Ứng dụng sẽ tự thử lại; bạn vẫn có thể tải dữ liệu thủ công.");
                }

                int delay = retrySeconds[Math.Min(retryIndex, retrySeconds.Length - 1)];
                retryIndex = Math.Min(retryIndex + 1, retrySeconds.Length - 1);
                try { await Task.Delay(TimeSpan.FromSeconds(delay), cancellationToken).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
            }
        }

        private async Task ReceiveLoopAsync(ClientWebSocket socket, CancellationToken cancellationToken)
        {
            var buffer = new byte[16 * 1024];
            while (socket.State == WebSocketState.Open && !cancellationToken.IsCancellationRequested)
            {
                var message = new StringBuilder();
                WebSocketReceiveResult result;
                do
                {
                    result = await socket.ReceiveAsync(
                        new ArraySegment<byte>(buffer), cancellationToken).ConfigureAwait(false);
                    if (result.MessageType == WebSocketMessageType.Close)
                        return;
                    if (result.MessageType == WebSocketMessageType.Text)
                        message.Append(Encoding.UTF8.GetString(buffer, 0, result.Count));
                    if (message.Length > 1024 * 1024)
                        throw new WebSocketException("Gói Realtime vượt quá giới hạn an toàn.");
                }
                while (!result.EndOfMessage);

                if (result.MessageType == WebSocketMessageType.Text)
                    ProcessMessage(message.ToString());
            }
        }

        private void ProcessMessage(string json)
        {
            Dictionary<string, object> message;
            try { message = _serializer.Deserialize<Dictionary<string, object>>(json); }
            catch { return; }
            if (message == null) return;

            string eventName = ReadString(message, "event");
            if (string.Equals(eventName, "postgres_changes", StringComparison.Ordinal))
            {
                // Do not inspect or log patient fields from the Realtime payload.
                if (_onAppointmentsChanged != null) _onAppointmentsChanged();
                return;
            }

            if (string.Equals(eventName, "phx_reply", StringComparison.Ordinal))
            {
                object payloadObject;
                var payload = message.TryGetValue("payload", out payloadObject)
                    ? payloadObject as Dictionary<string, object> : null;
                string status = ReadString(payload, "status");
                object responseObject;
                var response = payload != null && payload.TryGetValue("response", out responseObject)
                    ? responseObject as Dictionary<string, object> : null;

                // Only the channel-join reply contains the postgres_changes subscription list.
                // Trigger a full snapshot after every successful join, including reconnects,
                // so changes made while this client was offline are backfilled.
                if (status == "ok" && response != null && response.ContainsKey("postgres_changes"))
                {
                    NotifyStatus("Đã bật tự đồng bộ lịch hẹn.");
                    if (_onAppointmentsChanged != null) _onAppointmentsChanged();
                }
                else if (status == "error")
                {
                    NotifyStatus("Máy chủ chưa chấp nhận đăng ký Realtime. Vẫn có thể tải dữ liệu thủ công.");
                    throw new WebSocketException("Không đăng ký được kênh Realtime.");
                }
                return;
            }

            if (string.Equals(eventName, "phx_error", StringComparison.Ordinal) ||
                string.Equals(eventName, "phx_close", StringComparison.Ordinal))
                throw new WebSocketException("Kênh Realtime đã đóng.");
        }

        private async Task HeartbeatLoopAsync(ClientWebSocket socket, CancellationToken cancellationToken)
        {
            while (!cancellationToken.IsCancellationRequested && socket.State == WebSocketState.Open)
            {
                await Task.Delay(TimeSpan.FromSeconds(20), cancellationToken).ConfigureAwait(false);
                await SendAsync(socket, new Dictionary<string, object>
                {
                    { "topic", "phoenix" },
                    { "event", "heartbeat" },
                    { "payload", new Dictionary<string, object>() },
                    { "ref", NextRef() }
                }, cancellationToken).ConfigureAwait(false);
            }
        }

        private async Task SendAsync(
            ClientWebSocket socket, Dictionary<string, object> message,
            CancellationToken cancellationToken)
        {
            string json = _serializer.Serialize(message);
            byte[] bytes = Encoding.UTF8.GetBytes(json);
            await _sendLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await socket.SendAsync(new ArraySegment<byte>(bytes),
                    WebSocketMessageType.Text, true, cancellationToken).ConfigureAwait(false);
            }
            finally { _sendLock.Release(); }
        }

        private Uri BuildWebSocketUri()
        {
            string root = _options.ProjectUrl.TrimEnd('/');
            string schemeRoot;
            if (root.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                schemeRoot = "wss://" + root.Substring(8);
            else if (root.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
                schemeRoot = "ws://" + root.Substring(7);
            else
                throw new InvalidOperationException("Project URL không hợp lệ cho Realtime.");

            return new Uri(schemeRoot + "/realtime/v1/websocket?apikey=" +
                Uri.EscapeDataString(_options.PublishableKey) + "&vsn=1.0.0");
        }

        private string NextRef()
        {
            return Interlocked.Increment(ref _messageRef).ToString(
                System.Globalization.CultureInfo.InvariantCulture);
        }

        private static string ReadString(Dictionary<string, object> values, string key)
        {
            object value;
            return values != null && values.TryGetValue(key, out value) && value != null
                ? Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture)
                : null;
        }

        private void NotifyStatus(string message)
        {
            if (_onStatusChanged != null) _onStatusChanged(message);
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _sendLock.Dispose();
        }
    }
}
