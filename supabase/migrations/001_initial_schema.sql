-- So Hen CT - Supabase shared database (Phase 1)
-- Apply in Supabase SQL Editor only after the hospital approves this hosting arrangement.
-- Never put the service_role key in the desktop application.

create extension if not exists pgcrypto;

create table if not exists public.organizations (
    id uuid primary key default gen_random_uuid(),
    name text not null,
    created_at timestamptz not null default now()
);

create table if not exists public.organization_members (
    organization_id uuid not null references public.organizations(id) on delete cascade,
    user_id uuid not null references auth.users(id) on delete cascade,
    role text not null default 'viewer' check (role in ('admin', 'scheduler', 'returner', 'viewer')),
    created_at timestamptz not null default now(),
    primary key (organization_id, user_id)
);

create index if not exists ix_org_members_user
    on public.organization_members(user_id);

create table if not exists public.appointments (
    id uuid primary key default gen_random_uuid(),
    organization_id uuid not null references public.organizations(id) on delete restrict,
    legacy_local_id bigint,
    patient_code text not null,
    patient_name text not null,
    department text not null default '',
    exam_code text not null default '',
    service_name text not null default '',
    injection_status text not null default '',
    appointment_date date not null,
    shift text not null default '',
    status text not null default 'Đã hẹn',
    created_at timestamptz not null default now(),
    returned_at timestamptz,
    created_by uuid references auth.users(id),
    updated_by uuid references auth.users(id),
    updated_at timestamptz not null default now(),
    row_version bigint not null default 1,
    deleted_at timestamptz,
    constraint ck_appointments_status
      check (status in ('Đã hẹn', 'Đã trả lịch', 'Đã trả hẹn'))
);

create index if not exists ix_appointments_org_date
    on public.appointments(organization_id, appointment_date)
    where deleted_at is null;

create index if not exists ix_appointments_org_patient
    on public.appointments(organization_id, patient_code)
    where deleted_at is null;

create index if not exists ix_appointments_org_exam
    on public.appointments(organization_id, patient_code, exam_code)
    where deleted_at is null;

create table if not exists public.appointment_audit (
    id bigint generated always as identity primary key,
    organization_id uuid not null references public.organizations(id) on delete restrict,
    appointment_id uuid not null references public.appointments(id) on delete restrict,
    action text not null,
    action_at timestamptz not null default now(),
    note text not null default '',
    actor_user_id uuid references auth.users(id),
    client_id text not null default ''
);

create index if not exists ix_appointment_audit_org_time
    on public.appointment_audit(organization_id, action_at desc);

create or replace function public.is_org_member(target_org uuid)
returns boolean
language sql
stable
security definer
set search_path = public
as $$
  select exists (
    select 1
    from public.organization_members m
    where m.organization_id = target_org
      and m.user_id = auth.uid()
  );
$$;

create or replace function public.can_manage_appointments(target_org uuid)
returns boolean
language sql
stable
security definer
set search_path = public
as $$
  select exists (
    select 1
    from public.organization_members m
    where m.organization_id = target_org
      and m.user_id = auth.uid()
      and m.role in ('admin', 'scheduler', 'returner')
  );
$$;

create or replace function public.set_appointment_revision()
returns trigger
language plpgsql
set search_path = public
as $$
begin
  new.updated_at := now();
  new.row_version := old.row_version + 1;
  new.updated_by := auth.uid();
  return new;
end;
$$;

drop trigger if exists trg_appointments_revision on public.appointments;
create trigger trg_appointments_revision
before update on public.appointments
for each row execute function public.set_appointment_revision();

alter table public.organizations enable row level security;
alter table public.organization_members enable row level security;
alter table public.appointments enable row level security;
alter table public.appointment_audit enable row level security;

drop policy if exists "members read own organizations" on public.organizations;
create policy "members read own organizations"
on public.organizations for select to authenticated
using (public.is_org_member(id));

drop policy if exists "members read own membership" on public.organization_members;
create policy "members read own membership"
on public.organization_members for select to authenticated
using (user_id = auth.uid() or public.is_org_member(organization_id));

drop policy if exists "members read appointments" on public.appointments;
create policy "members read appointments"
on public.appointments for select to authenticated
using (public.is_org_member(organization_id));

drop policy if exists "authorized staff create appointments" on public.appointments;
create policy "authorized staff create appointments"
on public.appointments for insert to authenticated
with check (
  public.can_manage_appointments(organization_id)
  and (created_by is null or created_by = auth.uid())
);

drop policy if exists "authorized staff update appointments" on public.appointments;
create policy "authorized staff update appointments"
on public.appointments for update to authenticated
using (public.can_manage_appointments(organization_id))
with check (public.can_manage_appointments(organization_id));

drop policy if exists "members read appointment audit" on public.appointment_audit;
create policy "members read appointment audit"
on public.appointment_audit for select to authenticated
using (public.is_org_member(organization_id));

drop policy if exists "authorized staff append appointment audit" on public.appointment_audit;
create policy "authorized staff append appointment audit"
on public.appointment_audit for insert to authenticated
with check (
  public.can_manage_appointments(organization_id)
  and (actor_user_id is null or actor_user_id = auth.uid())
);

-- Enable Realtime for appointment changes. Safe to run repeatedly.
do $$
begin
  if not exists (
    select 1
    from pg_publication_tables
    where pubname = 'supabase_realtime'
      and schemaname = 'public'
      and tablename = 'appointments'
  ) then
    alter publication supabase_realtime add table public.appointments;
  end if;
end
$$;

-- Initial organization and member enrollment are intentionally manual.
-- 1) Create two users in Supabase Authentication.
-- 2) Insert one organization and keep its returned UUID.
-- 3) Add each auth.users.id to organization_members with the desired role.
-- Do not disable RLS and do not expose service_role credentials to the app.
