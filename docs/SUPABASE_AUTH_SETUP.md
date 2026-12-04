# Supabase Auth foundation for Sổ hẹn CT

## Current scope
The WPF project now has an isolated Auth foundation:
- Password sign-in through Supabase Auth.
- Refresh-token renewal.
- Current-user lookup.
- Sign-out and local session clearing.
- Windows DPAPI encryption scoped to the current Windows user.
- No password persistence and no token/body logging.

The Settings page now contains fields to configure the project URL and publishable key, plus Supabase email/password sign-in and sign-out controls. The login UI stores no password. After sign-in, the app queries the current user's organization memberships through the RLS-protected REST endpoint. The client-side RPC layer for create, reschedule, return, soft-delete, and restore is present. These RPC methods are not yet connected to the appointment screens; online-only write gating, cloud reads/cache refresh, and Realtime subscription are not wired yet.

## Per-machine configuration
Create this file on each test workstation:

`%LocalAppData%\PatientAppointmentManager\cloud.json`

Example shape (use the project's real URL and publishable key; never put a secret/service_role key here):

```json
{
  "ProjectUrl": "https://YOUR-PROJECT-REF.supabase.co",
  "PublishableKey": "YOUR_SUPABASE_PUBLISHABLE_KEY"
}
```

The publishable key is a client key, not an authorization mechanism. Supabase Auth, RLS, organization membership, and role-checked RPCs remain mandatory.

## Safe test sequence
1. Use a disposable Supabase project, not the production project.
2. Create synthetic Auth users only.
3. Apply migrations 001–006 in order after reviewing them.
4. Configure one workstation with the test project URL and publishable key.
5. Open Settings in the Internet branch, enter the test project URL and publishable key, save, then sign in with a synthetic Auth user. Confirm the account has exactly one test organization membership and an expected role.
6. Verify invalid credentials fail, valid credentials create a DPAPI-protected session, restart preserves the session for the same Windows user, and a different Windows account cannot decrypt it.
7. Verify refresh rotates and stores the new refresh token.
8. Verify sign-out revokes the server session and removes the local encrypted session.
9. Test each RPC with synthetic appointment data and all four roles. Reuse the same request UUID only when retrying the same user action.
10. Verify the duplicate RPC response for exact patient_code + exam_code matches, and verify same patient_code with a different exam_code succeeds.

Do not use real patient information during this phase. Never distribute a service_role key, database password, or secret API key with the desktop application.

## Build and integration status
The Supabase Auth UI, DPAPI session store, membership lookup client, and appointment RPC client have been added to the Internet branch. The RPC client is infrastructure only; appointment screens still use the existing SQLite code until the cloud read/cache layer and online-only write gate are implemented.

A new GitHub Actions run has not yet been observed for these latest commits. Before using the branch, manually run **Actions → Build SoHenBN → Run workflow** with branch `feature/internet-multimachine`, then inspect the build result. A successful compile alone does not verify Supabase connectivity or SQL behavior.
