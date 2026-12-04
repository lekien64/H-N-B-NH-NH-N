# Sổ hẹn CT – Supabase security test matrix

This is a pre-production test plan. It is not evidence that the SQL has already been executed.
Run only in a disposable Supabase project with synthetic accounts and synthetic appointment rows.

## Required migration order
1. `001_initial_schema.sql`
2. `002_controlled_appointment_writes.sql`
3. `003_restore_appointment.sql`
4. `004_admin_only_deleted_appointments.sql`
5. `005_harden_function_privileges.sql`
6. `006_duplicate_rule_patient_and_exam.sql`

## Synthetic users
Create four Auth users and manually enroll them in the same test organization:
- `viewer`: role `viewer`
- `scheduler`: role `scheduler`
- `returner`: role `returner`
- `admin`: role `admin`

Do not create membership from the desktop client. Organization and membership provisioning remains a trusted administrator operation outside the client.

## Role matrix

| Operation | Viewer | Scheduler | Returner | Admin |
|---|---:|---:|---:|---:|
| Read active appointments | Yes | Yes | Yes | Yes |
| Read soft-deleted appointments | No | No | No | Yes |
| Create appointment RPC | No | Yes | No | Yes |
| Reschedule appointment RPC | No | Yes | No | Yes |
| Return appointment RPC | No | No | Yes | Yes |
| Soft-delete appointment RPC | No | No | No | Yes |
| Restore appointment RPC | No | No | No | Yes |

All users must be unable to write directly to `appointments`, `appointment_audit`, `organizations`, or `organization_members` through the public client API.

## Required behavior and abuse tests

1. **Anonymous access:** anon cannot read organization data or execute helper/write RPC functions.
2. **Cross-organization access:** a user in organization A cannot read or mutate organization B rows, even when a UUID is supplied directly.
3. **Role escalation:** authenticated users cannot insert/update/delete their own `organization_members` row or change their role.
4. **Soft-delete visibility:** viewer/scheduler/returner cannot select deleted rows; admin can.
5. **Optimistic concurrency:** two clients read the same `row_version`; after client A updates, client B's stale mutation must fail with a conflict.
6. **Idempotency:** repeating the same request UUID by the same actor and action returns the original response and does not create a second row or audit event.
7. **Request UUID reuse:** reusing one request UUID for a different actor/action must fail safely and must not return another actor's response.
8. **Atomic audit:** force an audit insert failure in the disposable project and verify the appointment mutation rolls back with it.
9. **Restore:** only admin can restore; restore requires the current row version and writes one audit event.
10. **Duplicate rule:** same organization + exact same non-empty patient_code + exact same non-empty exam_code + active status must be rejected as a second active appointment. Same patient_code with a different exam_code must be allowed. Returned or soft-deleted rows must not block a new appointment.
11. **Concurrent create:** run two create RPCs concurrently with different request UUIDs but the same patient_code/exam_code; only one active row may exist. The other call must return `result = duplicate`.
12. **Missing identifiers:** verify the WPF client blocks cloud creation when patient_code or exam_code is blank.
13. **Online-only client:** disconnected or expired-session clients must not queue writes for later replay.
14. **Realtime recovery:** after reconnect, client refreshes from PostgreSQL and does not rely only on missed Realtime events.
15. **Sensitive logging:** verify names, patient codes, passwords, access tokens and refresh tokens are absent from logs.

## Known items not yet implemented or verified

- SQL migrations have not yet been executed against a Supabase project.
- RPC behavior, RLS behavior, grants, unique-index behavior, and trigger behavior have not yet been integration-tested.
- WPF has not yet implemented Supabase Auth, session storage, online gating, RPC calls, duplicate-result handling, or Realtime refresh.
- The duplicate business rule is now defined and migration 006 encodes it, but it remains unverified until tested against synthetic data.
- No real patient data may be used for these tests.
