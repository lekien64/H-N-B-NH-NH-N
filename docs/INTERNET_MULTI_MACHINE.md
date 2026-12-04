# Sổ hẹn CT – Internet multi-machine

## Baseline and isolation
- Development branch: `feature/internet-multimachine`
- Baseline commit: `2a90136c89a521c7b1a41b978755079e121a5bbe`
- The stable single-machine branch and its data are not modified.
- LAN branches are not used as the implementation base.

## Operating mode: online required (Option A)
- A client must have an authenticated Internet connection before it can create, edit, return, or delete appointment data.
- When disconnected, the application may show clearly marked cached/read-only information, but must reject all write operations.
- Reconnection triggers a fresh server read; there is no offline write queue and no later merge of offline edits.

## Target architecture
- WPF desktop client remains .NET Framework 4.8, SQLite and CefSharp 109.1.110 until compatibility is explicitly tested.
- Supabase Auth identifies each operator/device with an individual account.
- Supabase PostgreSQL is the single authoritative appointment store.
- Row Level Security restricts records by organization membership and role.
- Realtime is a notification mechanism; clients must re-fetch authoritative rows and handle reconnect/backfill.
- Never ship a Supabase service-role/secret key in the desktop application. Use the publishable key with authenticated user sessions.
- Google Drive remains backup/restore only, not a concurrent synchronization mechanism.

## Required safety and consistency rules
- Every mutation requires a valid authenticated session and server-side authorization.
- Use optimistic concurrency (row version) so stale clients cannot silently overwrite newer edits.
- Return/edit operations must be atomic and idempotent where possible.
- Preserve soft-delete/audit history; only authorized administrators can perform destructive maintenance.
- Do not log patient names, patient codes, access tokens, or passwords.
- Do not upload real patient data until the hospital has approved the cloud provider, region, security controls, and data-processing arrangement.

## Delivery sequence
1. Inspect and map the existing WPF SQLite read/write paths.
2. Review the existing Supabase schema/migration and align it to the stable baseline.
3. Implement Auth/session management and an online-required connectivity gate.
4. Implement server-backed appointment repository and transactional mutations.
5. Implement Realtime invalidation, reconnect refresh, and concurrency conflict UI.
6. Add controlled, audited SQLite-to-cloud migration with backup, dry-run counts, and rollback.
7. Build and test two clients, including simultaneous edits, token expiry, disconnect/reconnect, and authorization failures.
8. Expand to 6–10 clients only after the two-client tests pass.

## Current status
This document records the confirmed product decision and implementation guardrails. It does not claim that WPF cloud connectivity, migration, or a successful build has been implemented.
