using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace PatientAppointmentManager.Cloud
{
    public sealed class SupabaseAuthClient : IDisposable
    {
        private readonly SupabaseOptions _options;
        private readonly CloudSessionStore _sessionStore;
        private readonly HttpClient _http;
        private readonly SemaphoreSlim _sessionLock = new SemaphoreSlim(1, 1);
        private bool _disposed;

        public SupabaseAuthClient(SupabaseOptions options, CloudSessionStore sessionStore)
        {
            _options = options ?? throw new ArgumentNullException(nameof(options));
            _sessionStore = sessionStore ?? throw new ArgumentNullException(nameof(sessionStore));

            if (!_options.IsConfigured)
                throw new InvalidOperationException("Chưa cấu hình Supabase URL và publishable key.");

            // Đặt TLS 1.2 tường minh để .NET Framework trên Windows 7 không chọn giao thức cũ.
            ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12;
            _http = new HttpClient();
            _http.Timeout = TimeSpan.FromSeconds(20);
            _http.DefaultRequestHeaders.TryAddWithoutValidation("apikey", _options.PublishableKey);
        }

        public async Task<SupabaseSession> SignInWithPasswordAsync(
            string email, string password, CancellationToken cancellationToken)
        {
            ThrowIfDisposed();
            if (string.IsNullOrWhiteSpace(email) || string.IsNullOrEmpty(password))
                throw new ArgumentException("Vui lòng nhập email và mật khẩu.");

            var payload = new Dictionary<string, object>
            {
                { "email", email.Trim() },
                { "password", password }
            };

            string json = await SendJsonAsync(
                HttpMethod.Post, "auth/v1/token?grant_type=password",
                payload, null, cancellationToken).ConfigureAwait(false);

            SupabaseSession session = ParseSession(json);
            _sessionStore.Save(session);
            return session;
        }

        public async Task<SupabaseSession> RefreshSessionAsync(
            CancellationToken cancellationToken)
        {
            ThrowIfDisposed();
            await _sessionLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                SupabaseSession current = _sessionStore.Load();
                if (current == null || string.IsNullOrWhiteSpace(current.RefreshToken))
                    return null;

                var payload = new Dictionary<string, object>
                {
                    { "refresh_token", current.RefreshToken }
                };

                string json = await SendJsonAsync(
                    HttpMethod.Post, "auth/v1/token?grant_type=refresh_token",
                    payload, null, cancellationToken).ConfigureAwait(false);

                SupabaseSession refreshed = ParseSession(json);
                _sessionStore.Save(refreshed);
                return refreshed;
            }
            finally
            {
                _sessionLock.Release();
            }
        }

        public async Task<string> GetValidAccessTokenAsync(CancellationToken cancellationToken)
        {
            ThrowIfDisposed();
            await _sessionLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                SupabaseSession session = _sessionStore.Load();
                if (session == null || string.IsNullOrWhiteSpace(session.AccessToken))
                    return null;

                if (session.ExpiresAtUtc <= DateTime.UtcNow.AddMinutes(1))
                {
                    if (string.IsNullOrWhiteSpace(session.RefreshToken)) return null;

                    var payload = new Dictionary<string, object>
                    {
                        { "refresh_token", session.RefreshToken }
                    };
                    string json;
                    try
                    {
                        json = await SendJsonAsync(
                            HttpMethod.Post, "auth/v1/token?grant_type=refresh_token",
                            payload, null, cancellationToken).ConfigureAwait(false);
                    }
                    catch (HttpRequestException ex)
                    {
                        if (ex.Message.Contains("HTTP 400") || ex.Message.Contains("HTTP 401"))
                        {
                            _sessionStore.Clear();
                            throw new InvalidOperationException(
                                "Phiên đăng nhập đã hết hạn hoặc bị thu hồi. Vui lòng đăng nhập lại để tiếp tục.", ex);
                        }
                        throw;
                    }
                    session = ParseSession(json);
                    _sessionStore.Save(session);
                }

                return session.AccessToken;
            }
            finally
            {
                _sessionLock.Release();
            }
        }

        public async Task<Dictionary<string, object>> GetCurrentUserAsync(
            CancellationToken cancellationToken)
        {
            string token = await GetValidAccessTokenAsync(cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(token)) return null;

            string json = await SendJsonAsync(
                HttpMethod.Get, "auth/v1/user", null, token, cancellationToken)
                .ConfigureAwait(false);

            return new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(json);
        }

        public async Task SignOutAsync(CancellationToken cancellationToken)
        {
            ThrowIfDisposed();
            string token = null;
            try
            {
                token = await GetValidAccessTokenAsync(cancellationToken).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(token))
                {
                    await SendJsonAsync(
                        HttpMethod.Post, "auth/v1/logout?scope=local", null, token, cancellationToken)
                        .ConfigureAwait(false);
                }
            }
            finally
            {
                _sessionStore.Clear();
            }
        }

        public SupabaseSession GetStoredSession()
        {
            ThrowIfDisposed();
            return _sessionStore.Load();
        }

        private async Task<string> SendJsonAsync(
            HttpMethod method,
            string path,
            object payload,
            string bearerToken,
            CancellationToken cancellationToken)
        {
            using (var request = new HttpRequestMessage(method, _options.BuildUri(path)))
            {
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                if (!string.IsNullOrWhiteSpace(bearerToken))
                    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);

                if (payload != null)
                {
                    string body = new JavaScriptSerializer().Serialize(payload);
                    request.Content = new StringContent(body, Encoding.UTF8, "application/json");
                }

                using (HttpResponseMessage response = await _http.SendAsync(
                    request, cancellationToken).ConfigureAwait(false))
                {
                    string responseBody = await response.Content.ReadAsStringAsync()
                        .ConfigureAwait(false);

                    if (!response.IsSuccessStatusCode)
                    {
                        // Do not include response bodies: providers may echo sensitive values.
                        throw new HttpRequestException(
                            "Supabase Auth trả về HTTP " +
                            ((int)response.StatusCode).ToString(CultureInfo.InvariantCulture) + ".");
                    }

                    return responseBody;
                }
            }
        }

        private static SupabaseSession ParseSession(string json)
        {
            var serializer = new JavaScriptSerializer();
            var data = serializer.Deserialize<Dictionary<string, object>>(json);
            if (data == null) throw new InvalidOperationException("Phản hồi đăng nhập không hợp lệ.");

            object userObject;
            var user = data.TryGetValue("user", out userObject)
                ? userObject as Dictionary<string, object>
                : null;

            string access = ReadString(data, "access_token");
            string refresh = ReadString(data, "refresh_token");
            if (string.IsNullOrWhiteSpace(access) || string.IsNullOrWhiteSpace(refresh))
                throw new InvalidOperationException("Supabase không trả về phiên đăng nhập hợp lệ.");

            int expiresIn = 3600;
            object expiresValue;
            if (data.TryGetValue("expires_in", out expiresValue))
                int.TryParse(Convert.ToString(expiresValue, CultureInfo.InvariantCulture),
                    NumberStyles.Integer, CultureInfo.InvariantCulture, out expiresIn);
            if (expiresIn <= 0) expiresIn = 3600;

            return new SupabaseSession
            {
                AccessToken = access,
                RefreshToken = refresh,
                TokenType = ReadString(data, "token_type"),
                UserId = user == null ? null : ReadString(user, "id"),
                Email = user == null ? null : ReadString(user, "email"),
                ExpiresAtUtc = DateTime.UtcNow.AddSeconds(expiresIn)
            };
        }

        private static string ReadString(Dictionary<string, object> values, string key)
        {
            object value;
            return values != null && values.TryGetValue(key, out value) && value != null
                ? Convert.ToString(value, CultureInfo.InvariantCulture)
                : null;
        }

        private void ThrowIfDisposed()
        {
            if (_disposed) throw new ObjectDisposedException(nameof(SupabaseAuthClient));
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _http.Dispose();
            _sessionLock.Dispose();
        }
    }
}
