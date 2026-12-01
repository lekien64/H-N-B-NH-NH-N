using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Web.Script.Serialization;

namespace PatientAppointmentManager.LanSync
{
    /// <summary>
    /// Strict parser/validator for the current OfflineSyncWorker wire format.
    /// This does not apply database changes and must not be treated as an enabled write API.
    /// </summary>
    public sealed class SyncOperationRequest
    {
        public string OperationId { get; private set; }
        public string ClientId { get; private set; }
        public string AppointmentId { get; private set; }
        public OfflineOperationType OperationType { get; private set; }
        public long? ExpectedRowVersion { get; private set; }
        public DateTime CreatedAtUtc { get; private set; }
        public IDictionary<string, object> Payload { get; private set; }
        public string RawJson { get; private set; }
        public string RequestHash { get; private set; }

        private SyncOperationRequest() { }

        public static SyncOperationRequest ParseAndValidate(string rawJson, string idempotencyKey, string authenticatedClientId)
        {
            if (string.IsNullOrWhiteSpace(rawJson))
                throw new InvalidDataException("Request body is empty.");
            if (Encoding.UTF8.GetByteCount(rawJson) > 256 * 1024)
                throw new InvalidDataException("Request body exceeds 256 KB.");
            if (string.IsNullOrWhiteSpace(authenticatedClientId))
                throw new UnauthorizedAccessException("Client authentication is required.");

            var serializer = new JavaScriptSerializer { MaxJsonLength = 256 * 1024, RecursionLimit = 16 };
            object parsed;
            try { parsed = serializer.DeserializeObject(rawJson); }
            catch (Exception) { throw new InvalidDataException("Request JSON is invalid."); }

            var body = parsed as Dictionary<string, object>;
            if (body == null) throw new InvalidDataException("Request must be a JSON object.");

            var request = new SyncOperationRequest();
            request.RawJson = rawJson;
            request.RequestHash = ComputeRequestHash(rawJson);
            request.OperationId = RequiredString(body, "operationId");
            request.ClientId = RequiredString(body, "clientId");
            request.AppointmentId = RequiredString(body, "appointmentId");

            Guid operationGuid;
            Guid appointmentGuid;
            if (!Guid.TryParseExact(request.OperationId, "D", out operationGuid) ||
                !Guid.TryParseExact(request.AppointmentId, "D", out appointmentGuid))
                throw new InvalidDataException("OperationId and AppointmentId must be GUID values in D format.");

            if (!FixedEquals(request.OperationId, idempotencyKey))
                throw new InvalidDataException("Idempotency-Key must match operationId.");
            if (!FixedEquals(request.ClientId, authenticatedClientId))
                throw new UnauthorizedAccessException("ClientId does not match the authenticated token.");

            string type = RequiredString(body, "operationType");
            OfflineOperationType operationType;
            if (!Enum.TryParse(type, false, out operationType) ||
                !Enum.IsDefined(typeof(OfflineOperationType), operationType))
                throw new InvalidDataException("Unsupported operationType.");
            request.OperationType = operationType;

            string created = RequiredString(body, "createdAtUtc");
            DateTime createdAt;
            if (!DateTime.TryParse(created, CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind, out createdAt) || createdAt.Kind != DateTimeKind.Utc)
                throw new InvalidDataException("createdAtUtc must be an ISO-8601 UTC timestamp.");
            request.CreatedAtUtc = createdAt;

            object versionValue;
            if (body.TryGetValue("expectedRowVersion", out versionValue) &&
                versionValue != null && versionValue != DBNull.Value)
            {
                long version;
                if (!long.TryParse(Convert.ToString(versionValue, CultureInfo.InvariantCulture),
                    NumberStyles.Integer, CultureInfo.InvariantCulture, out version) || version < 1)
                    throw new InvalidDataException("expectedRowVersion must be a positive integer.");
                request.ExpectedRowVersion = version;
            }

            object payloadValue;
            if (!body.TryGetValue("payload", out payloadValue))
                throw new InvalidDataException("payload is required.");
            request.Payload = payloadValue as Dictionary<string, object>;
            if (request.Payload == null)
                throw new InvalidDataException("payload must be a JSON object.");

            string payloadSyncId = RequiredString(request.Payload, "syncId");
            if (!FixedEquals(payloadSyncId, request.AppointmentId))
                throw new InvalidDataException("payload.syncId must match appointmentId.");

            ValidateOperationPayload(request);
            return request;
        }

        private static void ValidateOperationPayload(SyncOperationRequest request)
        {
            object value;
            switch (request.OperationType)
            {
                case OfflineOperationType.CreateAppointment:
                    if (request.ExpectedRowVersion.HasValue)
                        throw new InvalidDataException("CreateAppointment must not specify expectedRowVersion.");
                    RequiredString(request.Payload, "patientCode");
                    RequiredString(request.Payload, "patientName");
                    RequiredString(request.Payload, "department");
                    RequiredString(request.Payload, "examCode");
                    RequiredString(request.Payload, "serviceName");
                    RequiredString(request.Payload, "injectionStatus");
                    RequiredLocalTimestamp(request.Payload, "createdAt");
                    RequiredDate(request.Payload, "appointmentDate");
                    RequiredString(request.Payload, "shift");
                    if (RequiredString(request.Payload, "status") != "Đã hẹn")
                        throw new InvalidDataException("CreateAppointment status must be Đã hẹn.");
                    if (!request.Payload.TryGetValue("rowVersion", out value) || ToInt64(value) != 1)
                        throw new InvalidDataException("CreateAppointment rowVersion must be 1.");
                    break;

                case OfflineOperationType.ChangeAppointment:
                    ValidateNextVersion(request);
                    RequiredDate(request.Payload, "appointmentDate");
                    RequiredString(request.Payload, "shift");
                    break;

                case OfflineOperationType.ReturnAppointment:
                    ValidateNextVersion(request);
                    if (RequiredString(request.Payload, "status") != "Đã trả lịch")
                        throw new InvalidDataException("ReturnAppointment status is invalid.");
                    RequiredLocalTimestamp(request.Payload, "returnedAt");
                    break;

                case OfflineOperationType.DeleteAppointment:
                    if (!request.ExpectedRowVersion.HasValue)
                        throw new InvalidDataException("DeleteAppointment requires expectedRowVersion.");
                    RequiredUtcTimestamp(request.Payload, "deletedAt");
                    if (!request.Payload.TryGetValue("expectedRowVersion", out value) ||
                        ToInt64(value) != request.ExpectedRowVersion.Value)
                        throw new InvalidDataException("DeleteAppointment row version does not match request.");
                    break;

                default:
                    throw new InvalidDataException("Unsupported operation.");
            }
        }

        private static void ValidateNextVersion(SyncOperationRequest request)
        {
            if (!request.ExpectedRowVersion.HasValue)
                throw new InvalidDataException("Operation requires expectedRowVersion.");
            object expected;
            object next;
            if (!request.Payload.TryGetValue("expectedRowVersion", out expected) ||
                ToInt64(expected) != request.ExpectedRowVersion.Value ||
                !request.Payload.TryGetValue("rowVersion", out next) ||
                ToInt64(next) != request.ExpectedRowVersion.Value + 1)
                throw new InvalidDataException("Payload row version is inconsistent.");
        }

        private static long ToInt64(object value)
        {
            long result;
            if (value == null || !long.TryParse(Convert.ToString(value, CultureInfo.InvariantCulture),
                NumberStyles.Integer, CultureInfo.InvariantCulture, out result))
                throw new InvalidDataException("A row version must be an integer.");
            return result;
        }

        private static string RequiredString(IDictionary<string, object> values, string key)
        {
            object value;
            if (!values.TryGetValue(key, out value) || value == null || value == DBNull.Value)
                throw new InvalidDataException("Missing required field: " + key);
            string result = Convert.ToString(value, CultureInfo.InvariantCulture);
            if (string.IsNullOrWhiteSpace(result))
                throw new InvalidDataException("Empty required field: " + key);
            return result;
        }

        private static void RequiredDate(IDictionary<string, object> values, string key)
        {
            string value = RequiredString(values, key);
            DateTime parsed;
            if (!DateTime.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out parsed))
                throw new InvalidDataException(key + " must use yyyy-MM-dd.");
        }

        // Local timestamps are emitted by the existing desktop workflow as DateTime.Now.ToString("s").
        // Keep this exact format until the appointment model is migrated to explicit offsets.
        private static void RequiredLocalTimestamp(IDictionary<string, object> values, string key)
        {
            string value = RequiredString(values, key);
            DateTime parsed;
            if (!DateTime.TryParseExact(value, "yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out parsed))
                throw new InvalidDataException(key + " must use yyyy-MM-ddTHH:mm:ss local format.");
        }

        private static void RequiredUtcTimestamp(IDictionary<string, object> values, string key)
        {
            string value = RequiredString(values, key);
            DateTimeOffset parsed;
            if (!DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out parsed)
                || parsed.Offset != TimeSpan.Zero)
                throw new InvalidDataException(key + " must be an ISO-8601 UTC timestamp.");
        }

        private static string ComputeRequestHash(string rawJson)
        {
            using (var sha = SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(Encoding.UTF8.GetBytes(rawJson));
                var result = new StringBuilder(hash.Length * 2);
                foreach (byte value in hash) result.Append(value.ToString("x2", CultureInfo.InvariantCulture));
                return result.ToString();
            }
        }

        private static bool FixedEquals(string left, string right)
        {
            if (left == null || right == null) return false;
            byte[] a = Encoding.UTF8.GetBytes(left);
            byte[] b = Encoding.UTF8.GetBytes(right);
            int diff = a.Length ^ b.Length;
            int length = Math.Min(a.Length, b.Length);
            for (int i = 0; i < length; i++) diff |= a[i] ^ b[i];
            return diff == 0;
        }
    }
}
