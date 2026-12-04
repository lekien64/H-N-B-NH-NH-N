-- Sổ hẹn CT: enforce the approved duplicate rule (Phase 6)
-- A duplicate means BOTH patient_code and exam_code match,
-- within the same organization, among active (not returned/deleted) appointments.
-- Apply only after reviewing existing data in a non-production project.

-- Preflight: stop rather than silently deleting or merging existing appointments.
do $$
begin
  if exists (
    select 1
      from public.appointments
     where deleted_at is null
       and status = 'Đã hẹn'
       and btrim(coalesce(patient_code, '')) <> ''
       and btrim(coalesce(exam_code, '')) <> ''
     group by organization_id, patient_code, exam_code
    having count(*) > 1
  ) then
    raise exception 'duplicate_active_appointments_exist; review and resolve them before applying migration 006';
  end if;
end
$$;

-- Database-level guard protects against concurrent create/restore operations
-- even if a client bypasses the advisory-lock path.
create unique index if not exists uq_appointments_active_patient_exam
  on public.appointments (organization_id, patient_code, exam_code)
  where deleted_at is null
    and status = 'Đã hẹn'
    and btrim(coalesce(patient_code, '')) <> ''
    and btrim(coalesce(exam_code, '')) <> '';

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
  v_patient_code text := coalesce(p_patient_code, '');
  v_exam_code text := coalesce(p_exam_code, '');
begin
  if auth.uid() is null or not public.has_org_role(p_organization_id, array['admin','scheduler']) then
    raise exception 'permission_denied' using errcode = '42501';
  end if;
  if p_request_id is null then raise exception 'request_id_required'; end if;

  -- Idempotency lock: the same request cannot execute twice concurrently.
  perform pg_advisory_xact_lock(
    hashtextextended(p_organization_id::text || ':request:' || p_request_id::text, 0)
  );

  select response into v_existing
    from public.appointment_requests
   where organization_id = p_organization_id
     and request_id = p_request_id
     and actor_user_id = auth.uid()
     and action = 'create';
  if found then return v_existing; end if;

  -- Serialize creations for the same exact patient-code + exam-code pair.
  -- Empty identifiers are not treated as a reliable duplicate key.
  if btrim(v_patient_code) <> '' and btrim(v_exam_code) <> '' then
    perform pg_advisory_xact_lock(
      hashtextextended(
        p_organization_id::text || ':business-key:'
        || length(v_patient_code)::text || ':' || v_patient_code || ':'
        || length(v_exam_code)::text || ':' || v_exam_code,
        0
      )
    );

    select * into v_duplicate
      from public.appointments
     where organization_id = p_organization_id
       and patient_code = v_patient_code
       and exam_code = v_exam_code
       and status = 'Đã hẹn'
       and deleted_at is null
     order by created_at desc
     limit 1;

    if found then
      v_result := jsonb_build_object(
        'result', 'duplicate',
        'id', v_duplicate.id,
        'row_version', v_duplicate.row_version,
        'status', v_duplicate.status,
        'patient_code', v_duplicate.patient_code,
        'patient_name', v_duplicate.patient_name,
        'exam_code', v_duplicate.exam_code,
        'service_name', v_duplicate.service_name,
        'injection_status', v_duplicate.injection_status,
        'appointment_date', v_duplicate.appointment_date,
        'shift', v_duplicate.shift
      );

      insert into public.appointment_requests(
        organization_id, request_id, actor_user_id, action, response
      ) values (
        p_organization_id, p_request_id, auth.uid(), 'create', v_result
      );
      return v_result;
    end if;
  end if;

  -- The partial unique index is the final race-condition guard. This exception
  -- path also handles a concurrent restore that wins the insert race.
  begin
    insert into public.appointments(
      organization_id, patient_code, patient_name, department, exam_code,
      service_name, injection_status, appointment_date, shift, status, created_by, updated_by
    ) values (
      p_organization_id, v_patient_code, coalesce(p_patient_name, ''),
      coalesce(p_department, ''), v_exam_code, coalesce(p_service_name, ''),
      coalesce(p_injection_status, 'Chưa xác định'), p_appointment_date,
      coalesce(p_shift, ''), 'Đã hẹn', auth.uid(), auth.uid()
    ) returning * into v_row;
  exception when unique_violation then
    if btrim(v_patient_code) = '' or btrim(v_exam_code) = '' then
      raise;
    end if;

    select * into v_duplicate
      from public.appointments
     where organization_id = p_organization_id
       and patient_code = v_patient_code
       and exam_code = v_exam_code
       and status = 'Đã hẹn'
       and deleted_at is null
     order by created_at desc
     limit 1;

    if not found then raise; end if;

    v_result := jsonb_build_object(
      'result', 'duplicate',
      'id', v_duplicate.id,
      'row_version', v_duplicate.row_version,
      'status', v_duplicate.status,
      'patient_code', v_duplicate.patient_code,
      'patient_name', v_duplicate.patient_name,
      'exam_code', v_duplicate.exam_code,
      'service_name', v_duplicate.service_name,
      'injection_status', v_duplicate.injection_status,
      'appointment_date', v_duplicate.appointment_date,
      'shift', v_duplicate.shift
    );

    insert into public.appointment_requests(
      organization_id, request_id, actor_user_id, action, response
    ) values (
      p_organization_id, p_request_id, auth.uid(), 'create', v_result
    );
    return v_result;
  end;

  insert into public.appointment_audit(organization_id, appointment_id, action, actor_user_id)
    values (p_organization_id, v_row.id, 'Tạo lịch', auth.uid());

  v_result := jsonb_build_object(
    'result', 'created',
    'id', v_row.id,
    'row_version', v_row.row_version,
    'status', v_row.status
  );

  insert into public.appointment_requests(
    organization_id, request_id, actor_user_id, action, response
  ) values (
    p_organization_id, p_request_id, auth.uid(), 'create', v_result
  );
  return v_result;
end;
$$;

revoke all on function public.create_appointment(uuid, uuid, text, text, text, text, text, text, date, text)
  from public, anon;
grant execute on function public.create_appointment(uuid, uuid, text, text, text, text, text, text, date, text)
  to authenticated;

-- Important behavior:
-- * Only exact patient_code + exact exam_code matches are duplicates.
-- * Same patient with a different exam_code is allowed.
-- * Returned or soft-deleted appointments do not block a new appointment.
-- * If either code is blank, no duplicate key can be established; clients should
--   validate both identifiers before enabling cloud appointment creation.
-- * The WPF client must treat result='duplicate' as a duplicate response and
--   display the existing appointment, not as a successful new creation.
