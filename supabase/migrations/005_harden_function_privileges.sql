-- Sổ hẹn CT: harden SECURITY DEFINER function execution (Phase 5)
-- Apply after migrations 001 through 004.
-- Keep helper functions callable by authenticated RLS policies only.
-- Keep write RPCs callable by authenticated users; each RPC enforces role membership.

-- A trusted catalog-first search path prevents object shadowing by untrusted schemas.
alter function public.is_org_member(uuid)
  set search_path = pg_catalog, public, pg_temp;
alter function public.can_manage_appointments(uuid)
  set search_path = pg_catalog, public, pg_temp;
alter function public.has_org_role(uuid, text[])
  set search_path = pg_catalog, public, pg_temp;
alter function public.is_org_admin(uuid)
  set search_path = pg_catalog, public, pg_temp;

alter function public.create_appointment(uuid, uuid, text, text, text, text, text, text, date, text)
  set search_path = pg_catalog, public, pg_temp;
alter function public.reschedule_appointment(uuid, uuid, uuid, bigint, date, text)
  set search_path = pg_catalog, public, pg_temp;
alter function public.return_appointment(uuid, uuid, uuid, bigint)
  set search_path = pg_catalog, public, pg_temp;
alter function public.soft_delete_appointment(uuid, uuid, uuid, bigint)
  set search_path = pg_catalog, public, pg_temp;
alter function public.restore_appointment(uuid, uuid, uuid, bigint)
  set search_path = pg_catalog, public, pg_temp;

alter function public.set_appointment_revision()
  set search_path = pg_catalog, public, pg_temp;

-- RLS helper functions are not exposed to anonymous clients.
revoke all on function public.is_org_member(uuid) from public, anon;
revoke all on function public.can_manage_appointments(uuid) from public, anon;
revoke all on function public.is_org_admin(uuid) from public, anon;
grant execute on function public.is_org_member(uuid) to authenticated;
grant execute on function public.can_manage_appointments(uuid) to authenticated;
grant execute on function public.is_org_admin(uuid) to authenticated;

-- The role-check helper is an implementation detail called by SECURITY DEFINER RPCs.
revoke all on function public.has_org_role(uuid, text[]) from public, anon, authenticated;

-- Trigger functions are not an application API.
revoke all on function public.set_appointment_revision() from public, anon, authenticated;

-- Reassert the intended public RPC surface.
revoke all on function public.create_appointment(uuid, uuid, text, text, text, text, text, text, date, text)
  from public, anon;
revoke all on function public.reschedule_appointment(uuid, uuid, uuid, bigint, date, text)
  from public, anon;
revoke all on function public.return_appointment(uuid, uuid, uuid, bigint)
  from public, anon;
revoke all on function public.soft_delete_appointment(uuid, uuid, uuid, bigint)
  from public, anon;
revoke all on function public.restore_appointment(uuid, uuid, uuid, bigint)
  from public, anon;

grant execute on function public.create_appointment(uuid, uuid, text, text, text, text, text, text, date, text)
  to authenticated;
grant execute on function public.reschedule_appointment(uuid, uuid, uuid, bigint, date, text)
  to authenticated;
grant execute on function public.return_appointment(uuid, uuid, uuid, bigint)
  to authenticated;
grant execute on function public.soft_delete_appointment(uuid, uuid, uuid, bigint)
  to authenticated;
grant execute on function public.restore_appointment(uuid, uuid, uuid, bigint)
  to authenticated;

-- Verify in a non-production Supabase project:
-- 1) anon cannot execute any helper or write RPC.
-- 2) authenticated can use RLS-protected reads.
-- 3) authenticated can invoke RPCs but each operation still enforces its role.
-- 4) viewer/scheduler/returner/admin permissions match the approved role matrix.
