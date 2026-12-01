using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace PatientAppointmentManager.LanSync
{
    /// <summary>Sequential sender. Do not enable until server-side atomic idempotency is deployed.</summary>
    public sealed class OfflineSyncWorker : IDisposable
    {
        private readonly OfflineSyncStore _store;
        private readonly Uri _endpoint;
        private readonly string _token;
        private readonly HttpClient _http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        private readonly JavaScriptSerializer _json = new JavaScriptSerializer();
        private readonly SemaphoreSlim _gate = new SemaphoreSlim(1, 1);

        public OfflineSyncWorker(OfflineSyncStore store, string serverBaseUrl, string bearerToken)
        {
            if (store == null) throw new ArgumentNullException(nameof(store));
            if (string.IsNullOrWhiteSpace(serverBaseUrl) || string.IsNullOrWhiteSpace(bearerToken))
                throw new ArgumentException("Thiếu địa chỉ máy chủ hoặc token.");
            _store=store; _token=bearerToken;
            _endpoint=new Uri(new Uri(serverBaseUrl.TrimEnd('/')+"/"),"sync/operations");
            if (_endpoint.Scheme != Uri.UriSchemeHttps) throw new ArgumentException("Đồng bộ dữ liệu bệnh nhân chỉ được dùng HTTPS.");
        }

        public async Task<int> SynchronizePendingAsync(CancellationToken cancellationToken)
        {
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                int completed=0;
                while (!cancellationToken.IsCancellationRequested)
                {
                    OfflineSyncOperation op=_store.TryClaimNext();
                    if (op==null) break;
                    try
                    {
                        var body=new {
                            operationId=op.OperationId, clientId=op.ClientId, appointmentId=op.AppointmentId,
                            operationType=op.OperationType.ToString(), expectedRowVersion=op.ExpectedRowVersion,
                            createdAtUtc=op.CreatedAtUtc.ToString("o"), payload=_json.DeserializeObject(op.PayloadJson)
                        };
                        using (var request=new HttpRequestMessage(HttpMethod.Post,_endpoint))
                        {
                            request.Headers.Authorization=new AuthenticationHeaderValue("Bearer",_token);
                            request.Headers.Add("Idempotency-Key",op.OperationId);
                            request.Content=new StringContent(_json.Serialize(body),Encoding.UTF8,"application/json");
                            using (var response=await _http.SendAsync(request,cancellationToken).ConfigureAwait(false))
                            {
                                string responseBody=await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                                if (response.StatusCode==HttpStatusCode.Conflict) {
                                    _store.MarkConflict(op.OperationId,op.AppointmentId,"Dữ liệu máy chủ đã thay đổi; cần người dùng xử lý.",responseBody);
                                    // Stop the queue at the first conflict. Later operations may target
                                    // the same appointment and must not overtake an unresolved change.
                                    break;
                                }
                                if (response.IsSuccessStatusCode) { _store.MarkSynced(op.OperationId); completed++; continue; }
                                if ((int)response.StatusCode>=500 || response.StatusCode==HttpStatusCode.RequestTimeout
                                    || response.StatusCode==HttpStatusCode.NotFound) {
                                    _store.MarkRetry(op.OperationId,"Máy chủ chưa sẵn sàng: HTTP "+(int)response.StatusCode);
                                    break;
                                }
                                _store.MarkFailed(op.OperationId,"Máy chủ từ chối thao tác: HTTP "+(int)response.StatusCode);
                            }
                        }
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) {
                        _store.MarkRetry(op.OperationId,"Đã tạm dừng đồng bộ."); throw;
                    }
                    catch (Exception ex) { _store.MarkRetry(op.OperationId,ex.GetType().Name+": "+ex.Message); break; }
                }
                return completed;
            }
            finally { _gate.Release(); }
        }
        public void Dispose() { _http.Dispose(); _gate.Dispose(); }
    }
}
