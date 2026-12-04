using System;
using System.Threading;
using System.Threading.Tasks;
using PatientAppointmentManager.Data;
using PatientAppointmentManager.Models;

namespace PatientAppointmentManager.Cloud
{
    /// <summary>
    /// Online-only command boundary for appointment changes.
    /// Every mutation is sent to a server RPC first. The local SQLite database is
    /// refreshed only from a subsequent authoritative server snapshot.
    /// This class deliberately has no offline-write fallback.
    /// </summary>
    public sealed class CloudAppointmentCommandService : IDisposable
    {
        private readonly SupabaseAppointmentClient _commands;
        private readonly CloudAppointmentSyncService _sync;
        private bool _disposed;

        public CloudAppointmentCommandService(
            SupabaseOptions options,
            SupabaseAuthClient auth)
        {
            if (options == null) throw new ArgumentNullException(nameof(options));
            if (auth == null) throw new ArgumentNullException(nameof(auth));

            _commands = new SupabaseAppointmentClient(options, auth);
            _sync = new CloudAppointmentSyncService(options, auth);
        }

        public async Task<CloudAppointmentWriteResult> CreateAsync(
            string organizationId,
            Guid requestId,
            Appointment appointment,
            CancellationToken cancellationToken)
        {
            ThrowIfDisposed();
            Guid orgId = ParseOrganizationId(organizationId);
            ValidateRequestId(requestId);
            if (appointment == null) throw new ArgumentNullException(nameof(appointment));

            // The caller owns the idempotency key and must reuse it for retries
            // of this same user action.
            CloudAppointmentWriteResult result = await _commands.CreateAsync(
                orgId, requestId, appointment, cancellationToken).ConfigureAwait(false);

            // Both a successful create and a duplicate response must be reconciled
            // against the server snapshot before the UI treats the cache as current.
            await _sync.RefreshActiveAppointmentsAsync(
                orgId.ToString("D"), cancellationToken).ConfigureAwait(false);
            return result;
        }

        public async Task<CloudAppointmentWriteResult> RescheduleAsync(
            string organizationId,
            Guid requestId,
            long localAppointmentId,
            DateTime appointmentDate,
            string shift,
            CancellationToken cancellationToken)
        {
            ThrowIfDisposed();
            ValidateRequestId(requestId);
            CloudAppointmentIdentity identity = RequireIdentity(
                organizationId, localAppointmentId);

            CloudAppointmentWriteResult result = await _commands.RescheduleAsync(
                Guid.Parse(identity.OrganizationId),
                requestId,
                Guid.Parse(identity.CloudId),
                identity.RowVersion,
                appointmentDate,
                shift,
                cancellationToken).ConfigureAwait(false);

            await _sync.RefreshActiveAppointmentsAsync(
                identity.OrganizationId, cancellationToken).ConfigureAwait(false);
            return result;
        }

        public async Task<CloudAppointmentWriteResult> ReturnAsync(
            string organizationId,
            Guid requestId,
            long localAppointmentId,
            CancellationToken cancellationToken)
        {
            ThrowIfDisposed();
            ValidateRequestId(requestId);
            CloudAppointmentIdentity identity = RequireIdentity(
                organizationId, localAppointmentId);

            CloudAppointmentWriteResult result = await _commands.ReturnAsync(
                Guid.Parse(identity.OrganizationId),
                requestId,
                Guid.Parse(identity.CloudId),
                identity.RowVersion,
                cancellationToken).ConfigureAwait(false);

            await _sync.RefreshActiveAppointmentsAsync(
                identity.OrganizationId, cancellationToken).ConfigureAwait(false);
            return result;
        }

        public async Task<CloudAppointmentWriteResult> SoftDeleteAsync(
            string organizationId,
            Guid requestId,
            long localAppointmentId,
            CancellationToken cancellationToken)
        {
            ThrowIfDisposed();
            ValidateRequestId(requestId);
            CloudAppointmentIdentity identity = RequireIdentity(
                organizationId, localAppointmentId);

            CloudAppointmentWriteResult result = await _commands.SoftDeleteAsync(
                Guid.Parse(identity.OrganizationId),
                requestId,
                Guid.Parse(identity.CloudId),
                identity.RowVersion,
                cancellationToken).ConfigureAwait(false);

            await _sync.RefreshActiveAppointmentsAsync(
                identity.OrganizationId, cancellationToken).ConfigureAwait(false);
            return result;
        }

        private static CloudAppointmentIdentity RequireIdentity(
            string organizationId, long localAppointmentId)
        {
            Guid selectedOrg = ParseOrganizationId(organizationId);
            CloudAppointmentIdentity identity = Database.GetCloudIdentity(localAppointmentId);
            if (identity == null
                || string.IsNullOrWhiteSpace(identity.CloudId)
                || !Guid.TryParse(identity.OrganizationId, out Guid rowOrg)
                || rowOrg != selectedOrg)
            {
                throw new InvalidOperationException(
                    "Lịch này chưa được đồng bộ với tổ chức đang chọn. Hãy tải lại danh sách trước khi thao tác.");
            }

            if (identity.RowVersion < 1)
                throw new InvalidOperationException(
                    "Thiếu phiên bản dữ liệu máy chủ. Hãy tải lại danh sách trước khi thao tác.");

            return identity;
        }

        private static void ValidateRequestId(Guid requestId)
        {
            if (requestId == Guid.Empty)
                throw new ArgumentException("Thiếu mã yêu cầu idempotency.", nameof(requestId));
        }

        private static Guid ParseOrganizationId(string organizationId)
        {
            Guid id;
            if (!Guid.TryParse(organizationId, out id) || id == Guid.Empty)
                throw new InvalidOperationException("Chưa chọn tổ chức Internet hợp lệ.");
            return id;
        }

        private void ThrowIfDisposed()
        {
            if (_disposed) throw new ObjectDisposedException(nameof(CloudAppointmentCommandService));
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _commands.Dispose();
        }
    }
}
