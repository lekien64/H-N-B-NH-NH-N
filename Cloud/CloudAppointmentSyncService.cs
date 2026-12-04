using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using PatientAppointmentManager.Data;

namespace PatientAppointmentManager.Cloud
{
    /// <summary>
    /// Downloads the authoritative active appointment snapshot for one explicitly
    /// selected organization and applies it to the local read cache.
    /// It performs no writes to Supabase and never falls back to offline editing.
    /// </summary>
    public sealed class CloudAppointmentSyncService
    {
        private readonly SupabaseOptions _options;
        private readonly SupabaseAuthClient _auth;

        public CloudAppointmentSyncService(SupabaseOptions options, SupabaseAuthClient auth)
        {
            _options = options ?? throw new ArgumentNullException(nameof(options));
            _auth = auth ?? throw new ArgumentNullException(nameof(auth));
        }

        public async Task<int> RefreshActiveAppointmentsAsync(
            string organizationId,
            CancellationToken cancellationToken)
        {
            Guid orgId;
            if (!Guid.TryParse(organizationId, out orgId) || orgId == Guid.Empty)
                throw new ArgumentException("Tổ chức chưa được chọn hoặc mã tổ chức không hợp lệ.",
                    nameof(organizationId));

            // Fetch everything first. If the network request fails, the local cache
            // is left untouched rather than partially refreshed.
            IList<CloudAppointmentRecord> snapshot;
            using (var reader = new SupabaseAppointmentReadClient(_options, _auth))
            {
                snapshot = await reader.GetActiveAppointmentsAsync(orgId, cancellationToken)
                    .ConfigureAwait(false);
            }

            cancellationToken.ThrowIfCancellationRequested();
            Database.ApplyCloudSnapshot(snapshot, orgId.ToString("D"));
            return snapshot.Count;
        }
    }
}
