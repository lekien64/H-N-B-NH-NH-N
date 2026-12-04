-- Sổ hẹn CT: restrict soft-deleted appointment visibility (Phase 4)
-- Active appointments remain visible to organization members.
-- Soft-deleted appointments are visible only to organization admins.
-- Apply after migrations 001, 002, and 003.

create or replace function public.is_org_admin(target_org uuid)
returns boolean
language sql
stable
security definer
set search_path = public, pg_temp
as $$
  select exists (
    select 1
      from public.organization_members m
     where m.organization_id = target_org
       and m.user_id = auth.uid()
       and m.role = 'admin'
  );
$$;

revoke all on function public.is_org_admin(uuid) from public;
grant execute on function public.is_org_admin(uuid) to authenticated;

drop policy if exists "members read appointments" on public.appointments;

create policy "members read active appointments and admins read trash"
on public.appointments
for select
to authenticated
using (
  public.is_org_member(organization_id)
  and (
    deleted_at is null
    or public.is_org_admin(organization_id)
  )
);

comment on function public.is_org_admin(uuid) is
  'Returns whether the current authenticated user is an admin of the target organization.';

comment on policy "members read active appointments and admins read trash"
on public.appointments is
  'All organization members can read active appointments; only admins can read soft-deleted appointments.';

-- Verify in a non-production Supabase project:
-- 1) A viewer can select active appointments.
-- 2) A viewer cannot select rows where deleted_at is not null.
-- 3) An admin can select both active and soft-deleted appointments.
-- 4) The restore RPC remains callable only by admins and still checks row_version.
