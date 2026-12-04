-- Sổ hẹn CT: controlled restore API (Phase 3)
-- Depends on 001_initial_schema.sql and 002_controlled_appointment_writes.sql.
-- Restore is a distinct audited operation and is restricted to organization admins.

alter table public.appointment_requests
  drop constraint if exists appointment_requests_action_check;

alter table public.appointment_requests
  add constraint appointment_requests_action_check
  check (action in ('create', 'reschedule', 'return', 'soft_delete', 'restore'));

create or replace function public.restore_appointment(
    p_organization_id uuid,
    p_request_id uuid,
    p_appointment_id uuid,
    p_expected_version bigint
) returns jsonb
language plpgsql
security definer
set search_path = public, pg_temp
as $$
declare
  v_existing jsonb;
  v_row public.appointments%rowtype;
  v_result jsonb;
begin
  if auth.uid() is null
     or not public.has_org_role(p_organization_id, array['admin']) then
    raise exception 'permission_denied' using errcode = '42501';
  end if;

  if p_request_id is null then
    raise exception 'request_id_required';
  end if;

  perform pg_advisory_xact_lock(
    hashtextextended(p_organization_id::text || ':' || p_request_id::text, 0)
  );

  select response into v_existing
    from public.appointment_requests
   where organization_id = p_organization_id
     and request_id = p_request_id
     and actor_user_id = auth.uid()
     and action = 'restore';

  if found then
    return v_existing;
  end if;

  update public.appointments
     set deleted_at = null,
         updated_by = auth.uid()
   where id = p_appointment_id
     and organization_id = p_organization_id
     and deleted_at is not null
     and row_version = p_expected_version
   returning * into v_row;

  if not found then
    raise exception 'appointment_conflict_or_not_deleted'
      using errcode = '40001';
  end if;

  insert into public.appointment_audit(
    organization_id, appointment_id, action, actor_user_id
  ) values (
    p_organization_id, v_row.id, 'Khôi phục lịch đã xóa', auth.uid()
  );

  v_result := jsonb_build_object(
    'id', v_row.id,
    'row_version', v_row.row_version,
    'deleted_at', v_row.deleted_at,
    'status', v_row.status
  );

  insert into public.appointment_requests(
    organization_id, request_id, actor_user_id, action, response
  ) values (
    p_organization_id, p_request_id, auth.uid(), 'restore', v_result
  );

  return v_result;
end;
$$;

revoke all on function public.restore_appointment(uuid,uuid,uuid,bigint) from public;
grant execute on function public.restore_appointment(uuid,uuid,uuid,bigint) to authenticated;

-- Apply only in a non-production Supabase project after reviewing all migrations.
