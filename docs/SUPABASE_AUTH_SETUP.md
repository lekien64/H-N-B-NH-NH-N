# Supabase Auth foundation for Sổ hẹn CT

## Current scope
The WPF project now has an isolated Auth foundation:
- Password sign-in through Supabase Auth.
- Refresh-token renewal.
- Current-user lookup.
- Sign-out and local session clearing.
- Windows DPAPI encryption scoped to the current Windows user.
- No password persistence and no token/body logging.

The Settings page now contains fields to configure the project URL and publishable key, plus Supabase email/password sign-in and sign-out controls. The login UI stores no password. Organization membership verification, appointment RPC integration, online-only write gating, and Realtime subscription are not wired yet.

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
5. Open Settings in the Internet branch, enter the test project URL and publishable key, save, then sign in with a synthetic Auth user.
6. Verify invalid credentials fail, valid credentials create a DPAPI-protected session, restart preserves the session for the same Windows user, and a different Windows account cannot decrypt it.
7. Verify refresh rotates and stores the new refresh token.
8. Verify sign-out revokes the server session and removes the local encrypted session.

Do not use real patient information during this phase. Never distribute a service_role key, database password, or secret API key with the desktop application.
