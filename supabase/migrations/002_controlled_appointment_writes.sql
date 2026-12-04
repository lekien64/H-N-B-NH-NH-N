-- Sổ hẹn CT: controlled write API (Phase 2)
-- Apply only after hospital approval and after reviewing Phase 1 schema.
-- Desktop clients must call these RPC functions; do not write appointment tables directly.

create table if not exists public.appointment_requests (
    organization_id uuid not null references public.organizations(id) on delete restrict,
    request_id uuid not null,
    actor_user_id uuid not null references auth.users(id),
    action text not null check (action in ('create', 'reschedule', 'return', 'soft_delete')),
    response jsonb not null,
    created_at timestamptz not null default now(),
    primary key (organization_id, request_id)
);

alter table public.appointment_requests enable row level security;
revoke all on public.appointment_requests from anon, authenticated;

-- Prevent direct table writes from desktop clients. All writes go through checked RPCs.
revoke insert, update, delete on public.appointments from anon, authenticated;
grant select on public.appointments to authenticated;
revoke insert, update, delete on public.appointment_audit from anon, authenticated;
grant select on public.appointment_audit to authenticated;
revoke insert, update, delete on public.organization_members from anon, authenticated;
revoke insert, update, delete on public.organizations from anon, authenticated;

create or replace function public.has_org_role(target_org uuid, allowed_roles text[])
returns boolean
language sql stable security definer
set search_path = public, pg_temp
as $$
  select exists (
    select 1 from public.organization_members m
    where m.organization_id = target_org
      and m.user_id = auth.uid()
      and m.role = any(allowed_roles)
  );
$$;

create or replace function public.create_appointment(
    p_organization_id uuid, p_request_id uuid,
    p_patient_code text, p_patient_name text, p_department text,
    p_exam_code text, p_service_name text, p_injection_status text,
    p_appointment_date date, p_shift text
) returns jsonb
language plpgsql security definer
set search_path = public, pg_temp
as $$
declare v_existing jsonb; v_row public.appointments%rowtype; v_result jsonb;
begin
  if auth.uid() is null or not public.has_org_role(p_organization_id, array['admin','scheduler']) then
    raise exception 'permission_denied' using errcode = '42501';
  end if;
  if p_request_id is null then raise exception 'request_id_required'; end if;
  perform pg_advisory_xact_lock(hashtextextended(p_organization_id::text || ':' || p_request_id::text, 0));
  select response into v_existing from public.appointment_requests
   where organization_id=p_organization_id and request_id=p_request_id
     and actor_user_id=auth.uid() and action='create';
  if found then return v_existing; end if;
  insert into public.appointments(
    organization_id, patient_code, patient_name, department, exam_code,
    service_name, injection_status, appointment_date, shift, status, created_by, updated_by
  ) values (
    p_organization_id, coalesce(p_patient_code,''), coalesce(p_patient_name,''),
    coalesce(p_department,''), coalesce(p_exam_code,''), coalesce(p_service_name,''),
    coalesce(p_injection_status,'Chưa xác định'), p_appointment_date, coalesce(p_shift,''),
    'Đã hẹn', auth.uid(), auth.uid()
  ) returning * into v_row;
  insert into public.appointment_audit(organization_id, appointment_id, action, actor_user_id)
    values (p_organization_id, v_row.id, 'Tạo lịch', auth.uid());
  v_result := jsonb_build_object('id',v_row.id,'row_version',v_row.row_version,'status',v_row.status);
  insert into public.appointment_requests(organization_id,request_id,actor_user_id,action,response)
    values(p_organization_id,p_request_id,auth.uid(),'create',v_result);
  return v_result;
end;
$$;

create or replace function public.reschedule_appointment(
    p_organization_id uuid, p_request_id uuid, p_appointment_id uuid,
    p_expected_version bigint, p_appointment_date date, p_shift text
) returns jsonb
language plpgsql security definer
set search_path = public, pg_temp
as $$
declare v_existing jsonb; v_row public.appointments%rowtype; v_result jsonb;
begin
  if auth.uid() is null or not public.has_org_role(p_organization_id, array['admin','scheduler']) then
    raise exception 'permission_denied' using errcode = '42501';
  end if;
  if p_request_id is null then raise exception 'request_id_required'; end if;
  perform pg_advisory_xact_lock(hashtextextended(p_organization_id::text || ':' || p_request_id::text, 0));
  select response into v_existing from public.appointment_requests
   where organization_id=p_organization_id and request_id=p_request_id
     and actor_user_id=auth.uid() and action='reschedule';
  if found then return v_existing; end if;
  update public.appointments set appointment_date=p_appointment_date, shift=coalesce(p_shift,''), updated_by=auth.uid()
   where id=p_appointment_id and organization_id=p_organization_id and deleted_at is null
     and status='Đã hẹn' and row_version=p_expected_version
   returning * into v_row;
  if not found then raise exception 'appointment_conflict_or_not_active' using errcode = '40001'; end if;
  insert into public.appointment_audit(organization_id,appointment_id,action,note,actor_user_id)
    values(p_organization_id,v_row.id,'Đổi lịch',v_row.appointment_date::text || ' ' || v_row.shift,auth.uid());
  v_result := jsonb_build_object('id',v_row.id,'row_version',v_row.row_version,'status',v_row.status);
  insert into public.appointment_requests(organization_id,request_id,actor_user_id,action,response)
    values(p_organization_id,p_request_id,auth.uid(),'reschedule',v_result);
  return v_result;
end;
$$;

create or replace function public.return_appointment(
    p_organization_id uuid, p_request_id uuid, p_appointment_id uuid, p_expected_version bigint
) returns jsonb
language plpgsql security definer
set search_path = public, pg_temp
as $$
declare v_existing jsonb; v_row public.appointments%rowtype; v_result jsonb;
begin
  if auth.uid() is null or not public.has_org_role(p_organization_id, array['admin','returner']) then
    raise exception 'permission_denied' using errcode = '42501';
  end if;
  if p_request_id is null then raise exception 'request_id_required'; end if;
  perform pg_advisory_xact_lock(hashtextextended(p_organization_id::text || ':' || p_request_id::text, 0));
  select response into v_existing from public.appointment_requests
   where organization_id=p_organization_id and request_id=p_request_id
     and actor_user_id=auth.uid() and action='return';
  if found then return v_existing; end if;
  update public.appointments set status='Đã trả lịch', returned_at=now(), updated_by=auth.uid()
   where id=p_appointment_id and organization_id=p_organization_id and deleted_at is null
     and status='Đã hẹn' and row_version=p_expected_version
   returning * into v_row;
  if not found then raise exception 'appointment_conflict_or_not_active' using errcode = '40001'; end if;
  insert into public.appointment_audit(organization_id,appointment_id,action,actor_user_id)
    values(p_organization_id,v_row.id,'Trả lịch',auth.uid());
  v_result := jsonb_build_object('id',v_row.id,'row_version',v_row.row_version,'status',v_row.status,'returned_at',v_row.returned_at);
  insert into public.appointment_requests(organization_id,request_id,actor_user_id,action,response)
    values(p_organization_id,p_request_id,auth.uid(),'return',v_result);
  return v_result;
end;
$$;

create or replace function public.soft_delete_appointment(
    p_organization_id uuid, p_request_id uuid, p_appointment_id uuid, p_expected_version bigint
) returns jsonb
language plpgsql security definer
set search_path = public, pg_temp
as $$
declare v_existing jsonb; v_row public.appointments%rowtype; v_result jsonb;
begin
  if auth.uid() is null or not public.has_org_role(p_organization_id, array['admin']) then
    raise exception 'permission_denied' using errcode = '42501';
  end if;
  if p_request_id is null then raise exception 'request_id_required'; end if;
  perform pg_advisory_xact_lock(hashtextextended(p_organization_id::text || ':' || p_request_id::text, 0));
  select response into v_existing from public.appointment_requests
   where organization_id=p_organization_id and request_id=p_request_id
     and actor_user_id=auth.uid() and action='soft_delete';
  if found then return v_existing; end if;
  update public.appointments set deleted_at=now(), updated_by=auth.uid()
   where id=p_appointment_id and organization_id=p_organization_id and deleted_at is null
     and row_version=p_expected_version
   returning * into v_row;
  if not found then raise exception 'appointment_conflict_or_already_deleted' using errcode = '40001'; end if;
  insert into public.appointment_audit(organization_id,appointment_id,action,actor_user_id)
    values(p_organization_id,v_row.id,'Xóa mềm',auth.uid());
  v_result := jsonb_build_object('id',v_row.id,'row_version',v_row.row_version,'deleted_at',v_row.deleted_at);
  insert into public.appointment_requests(organization_id,request_id,actor_user_id,action,response)
    values(p_organization_id,p_request_id,auth.uid(),'soft_delete',v_result);
  return v_result;
end;
$$;

revoke all on function public.has_org_role(uuid,text[]) from public;
revoke all on function public.create_appointment(uuid,uuid,text,text,text,text,text,text,date,text) from public;
revoke all on function public.reschedule_appointment(uuid,uuid,uuid,bigint,date,text) from public;
revoke all on function public.return_appointment(uuid,uuid,uuid,bigint) from public;
revoke all on function public.soft_delete_appointment(uuid,uuid,uuid,bigint) from public;
grant execute on function public.create_appointment(uuid,uuid,text,text,text,text,text,text,date,text) to authenticated;
grant execute on function public.reschedule_appointment(uuid,uuid,uuid,bigint,date,text) to authenticated;
grant execute on function public.return_appointment(uuid,uuid,uuid,bigint) to authenticated;
grant execute on function public.soft_delete_appointment(uuid,uuid,uuid,bigint) to authenticated;

-- Review and test this migration in a non-production Supabase project first.
-- Existing broad Phase 1 policies are not a substitute for these explicit RPC role checks.