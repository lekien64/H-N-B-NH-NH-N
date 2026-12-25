-- Sổ hẹn BN: HIS reconciliation and service-based appointment identity.
-- Safe preflight: never merge or delete existing appointments automatically.

do $$
begin
  if exists (
    select 1
      from public.appointments
     where deleted_at is null
       and status in ('Đã hẹn', 'Chờ tiếp nhận', 'Hủy tiếp nhận')
       and btrim(coalesce(patient_code, '')) <> ''
       and btrim(coalesce(service_name, '')) <> ''
     group by organization_id,
              btrim(patient_code),
              lower(regexp_replace(btrim(service_name), '\s+', ' ', 'g'))
    having count(*) > 1
  ) then
    raise exception 'duplicate_active_patient_service_exists; review existing appointments before applying migration 009';
  end if;
end
$$;

-- Replace the old patient + exam-code identity with patient + service name.
drop index if exists public.uq_appointments_active_patient_exam;

alter table public.appointments
  drop constraint if exists ck_appointments_status;

update public.appointments
   set status = case
     when status = 'Đã hẹn' then 'Chờ tiếp nhận'
     when status = 'Đã trả lịch' then 'Đã trả hẹn'
     else status
   end
 where status in ('Đã hẹn', 'Đã trả lịch');

alter table public.appointments
  add constraint ck_appointments_status
  check (status in ('Chờ tiếp nhận', 'Hủy tiếp nhận', 'Đã trả hẹn'));

create unique index uq_appointments_active_patient_service
  on public.appointments (
    organization_id,
    btrim(patient_code),
    lower(regexp_replace(btrim(service_name), '\s+', ' ', 'g'))
  )
  where deleted_at is null
    and status in ('Chờ tiếp nhận', 'Hủy tiếp nhận')
    and btrim(coalesce(patient_code, '')) <> ''
    and btrim(coalesce(service_name, '')) <> '';

create or replace function public.create_appointment(
    p_organization_id uuid, p_request_id uuid,
    p_patient_code text, p_patient_name text, p_department text,
    p_exam_code text, p_service_name text, p_injection_status text,
    p_appointment_date date, p_shift text
) returns jsonb
language plpgsql security definer
set search_path = pg_catalog, public, pg_temp
as $$
declare
  v_existing jsonb;
  v_row public.appointments%rowtype;
  v_duplicate public.appointments%rowtype;
  v_result jsonb;
  v_patient text := btrim(coalesce(p_patient_code, ''));
  v_service text := lower(regexp_replace(btrim(coalesce(p_service_name, '')), '\s+', ' ', 'g'));
begin
  if auth.uid() is null or not public.has_org_role(p_organization_id, array['admin','scheduler']) then
    raise exception 'permission_denied' using errcode = '42501';
  end if;
  if p_request_id is null then raise exception 'request_id_required'; end if;
  if v_patient = '' or v_service = '' then
    raise exception 'patient_code_and_service_name_required';
  end if;

  perform pg_advisory_xact_lock(hashtextextended(
    p_organization_id::text || ':request:' || p_request_id::text, 0));
  select response into v_existing
    from public.appointment_requests
   where organization_id = p_organization_id and request_id = p_request_id
     and actor_user_id = auth.uid() and action = 'create';
  if found then return v_existing; end if;

  perform pg_advisory_xact_lock(hashtextextended(
    p_organization_id::text || ':patient-service:' ||
    length(v_patient)::text || ':' || v_patient || ':' || v_service, 0));

  select * into v_duplicate
    from public.appointments
   where organization_id = p_organization_id
     and btrim(patient_code) = v_patient
     and lower(regexp_replace(btrim(service_name), '\s+', ' ', 'g')) = v_service
     and status in ('Chờ tiếp nhận', 'Hủy tiếp nhận')
     and deleted_at is null
   order by created_at desc limit 1;

  if found then
    v_result := jsonb_build_object(
      'result','duplicate','id',v_duplicate.id,'row_version',v_duplicate.row_version,
      'status',v_duplicate.status,'patient_code',v_duplicate.patient_code,
      'patient_name',v_duplicate.patient_name,'exam_code',v_duplicate.exam_code,
      'service_name',v_duplicate.service_name,'injection_status',v_duplicate.injection_status,
      'appointment_date',v_duplicate.appointment_date,'shift',v_duplicate.shift);
  else
    insert into public.appointments(
      organization_id,patient_code,patient_name,department,exam_code,service_name,
      injection_status,appointment_date,shift,status,created_by,updated_by
    ) values (
      p_organization_id,v_patient,coalesce(p_patient_name,''),coalesce(p_department,''),
      coalesce(p_exam_code,''),btrim(coalesce(p_service_name,'')),
      coalesce(p_injection_status,'Chưa xác định'),p_appointment_date,
      coalesce(p_shift,''),'Chờ tiếp nhận',auth.uid(),auth.uid()
    ) returning * into v_row;
    insert into public.appointment_audit(organization_id,appointment_id,action,actor_user_id)
      values(p_organization_id,v_row.id,'Tạo lịch',auth.uid());
    v_result := jsonb_build_object('result','created','id',v_row.id,
      'row_version',v_row.row_version,'status',v_row.status);
  end if;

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
set search_path = pg_catalog, public, pg_temp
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
  update public.appointments set appointment_date=p_appointment_date,shift=coalesce(p_shift,''),
      updated_by=auth.uid()
   where id=p_appointment_id and organization_id=p_organization_id and deleted_at is null
     and status='Chờ tiếp nhận' and row_version=p_expected_version
   returning * into v_row;
  if not found then raise exception 'appointment_conflict_or_not_active' using errcode='40001'; end if;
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
set search_path = pg_catalog, public, pg_temp
as $$
declare v_existing jsonb; v_row public.appointments%rowtype; v_result jsonb;
begin
  if auth.uid() is null or not public.has_org_role(p_organization_id, array['admin','returner']) then
    raise exception 'permission_denied' using errcode='42501';
  end if;
  if p_request_id is null then raise exception 'request_id_required'; end if;
  perform pg_advisory_xact_lock(hashtextextended(p_organization_id::text || ':' || p_request_id::text, 0));
  select response into v_existing from public.appointment_requests
   where organization_id=p_organization_id and request_id=p_request_id
     and actor_user_id=auth.uid() and action='return';
  if found then return v_existing; end if;
  update public.appointments set status='Đã trả hẹn',returned_at=now(),updated_by=auth.uid()
   where id=p_appointment_id and organization_id=p_organization_id and deleted_at is null
     and status in ('Chờ tiếp nhận','Hủy tiếp nhận') and row_version=p_expected_version
   returning * into v_row;
  if not found then raise exception 'appointment_conflict_or_not_active' using errcode='40001'; end if;
  insert into public.appointment_audit(organization_id,appointment_id,action,actor_user_id)
    values(p_organization_id,v_row.id,'Trả hẹn',auth.uid());
  v_result := jsonb_build_object('id',v_row.id,'row_version',v_row.row_version,
    'status',v_row.status,'returned_at',v_row.returned_at);
  insert into public.appointment_requests(organization_id,request_id,actor_user_id,action,response)
    values(p_organization_id,p_request_id,auth.uid(),'return',v_result);
  return v_result;
end;
$$;

create or replace function public.reconcile_his_appointments(
    p_organization_id uuid,
    p_his_pairs jsonb
) returns jsonb
language plpgsql security definer
set search_path = pg_catalog, public, pg_temp
as $$
declare
  v_changed integer := 0;
  v_waiting integer := 0;
  v_cancelled integer := 0;
begin
  if auth.uid() is null or not public.has_org_role(p_organization_id, array['admin','scheduler']) then
    raise exception 'permission_denied' using errcode='42501';
  end if;
  if p_his_pairs is null or jsonb_typeof(p_his_pairs) <> 'array' then
    raise exception 'his_pairs_must_be_array';
  end if;
  if jsonb_array_length(p_his_pairs) = 0 then
    raise exception 'empty_his_snapshot_not_allowed';
  end if;
  if exists (
    select 1 from jsonb_array_elements(p_his_pairs) x
     where nullif(btrim(x->>'patient_code'),'') is null
        or nullif(btrim(x->>'service_name'),'') is null
  ) then raise exception 'his_pair_missing_patient_or_service'; end if;

  with his as (
    select distinct btrim(x->>'patient_code') patient_code,
      lower(regexp_replace(btrim(x->>'service_name'), '\s+', ' ', 'g')) service_key
    from jsonb_array_elements(p_his_pairs) x
  ), changed as (
    update public.appointments a
       set status = case when exists (
         select 1 from his h
          where h.patient_code=btrim(a.patient_code)
            and h.service_key=lower(regexp_replace(btrim(a.service_name), '\s+', ' ', 'g'))
       ) then 'Chờ tiếp nhận' else 'Hủy tiếp nhận' end,
       updated_by=auth.uid()
     where a.organization_id=p_organization_id
       and a.deleted_at is null
       and a.status in ('Chờ tiếp nhận','Hủy tiếp nhận')
       and a.status is distinct from case when exists (
         select 1 from his h
          where h.patient_code=btrim(a.patient_code)
            and h.service_key=lower(regexp_replace(btrim(a.service_name), '\s+', ' ', 'g'))
       ) then 'Chờ tiếp nhận' else 'Hủy tiếp nhận' end
     returning a.id,a.status
  )
  select count(*),count(*) filter(where status='Chờ tiếp nhận'),
         count(*) filter(where status='Hủy tiếp nhận')
    into v_changed,v_waiting,v_cancelled from changed;

  insert into public.appointment_audit(organization_id,appointment_id,action,actor_user_id,note)
  select p_organization_id,a.id,
         case when a.status='Chờ tiếp nhận' then 'Đối soát HIS: Chờ tiếp nhận'
              else 'Đối soát HIS: Hủy tiếp nhận' end,
         auth.uid(),'Cập nhật trạng thái từ ảnh chụp HIS đã xác minh'
    from public.appointments a
   where a.organization_id=p_organization_id
     and a.deleted_at is null
     and a.updated_by=auth.uid()
     and a.updated_at >= now() - interval '2 minutes'
     and a.status in ('Chờ tiếp nhận','Hủy tiếp nhận');

  return jsonb_build_object('updated',v_changed,'waiting',v_waiting,'cancelled',v_cancelled);
end;
$$;

revoke all on function public.create_appointment(uuid,uuid,text,text,text,text,text,text,date,text) from public,anon;
revoke all on function public.reschedule_appointment(uuid,uuid,uuid,bigint,date,text) from public,anon;
revoke all on function public.return_appointment(uuid,uuid,uuid,bigint) from public,anon;
revoke all on function public.reconcile_his_appointments(uuid,jsonb) from public,anon;
grant execute on function public.create_appointment(uuid,uuid,text,text,text,text,text,text,date,text) to authenticated;
grant execute on function public.reschedule_appointment(uuid,uuid,uuid,bigint,date,text) to authenticated;
grant execute on function public.return_appointment(uuid,uuid,uuid,bigint) to authenticated;
grant execute on function public.reconcile_his_appointments(uuid,jsonb) to authenticated;
