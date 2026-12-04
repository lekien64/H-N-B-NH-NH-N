-- Sổ hẹn CT: controlled legacy SQLite import (Phase 7)
-- Run only after migrations 001-006 and after the hosting/data-protection approval.
-- Import is admin-only, append-only, resumable by (organization_id, legacy_local_id).

create table if not exists public.legacy_import_batches (
    id uuid primary key default gen_random_uuid(),
    organization_id uuid not null references public.organizations(id) on delete restrict,
    source_fingerprint text not null,
    source_label text not null default 'SQLite legacy',
    started_by uuid not null references auth.users(id),
    started_at timestamptz not null default now(),
    finished_at timestamptz,
    source_count integer not null default 0,
    inserted_count integer not null default 0,
    skipped_count integer not null default 0,
    conflict_count integer not null default 0,
    unique (organization_id, source_fingerprint)
);

create table if not exists public.legacy_import_batch_items (
    batch_id uuid not null references public.legacy_import_batches(id) on delete cascade,
    legacy_local_id bigint not null,
    outcome text not null check (outcome in ('inserted','already_imported','duplicate_conflict','invalid')),
    appointment_id uuid,
    detail text not null default '',
    created_at timestamptz not null default now(),
    primary key (batch_id, legacy_local_id)
);

alter table public.legacy_import_batches enable row level security;
alter table public.legacy_import_batch_items enable row level security;
revoke all on public.legacy_import_batches, public.legacy_import_batch_items from anon, authenticated;
grant select on public.legacy_import_batches, public.legacy_import_batch_items to authenticated;

drop policy if exists "admins read legacy import batches" on public.legacy_import_batches;
create policy "admins read legacy import batches"
on public.legacy_import_batches for select to authenticated
using (public.has_org_role(organization_id, array['admin']));

drop policy if exists "admins read legacy import batch items" on public.legacy_import_batch_items;
create policy "admins read legacy import batch items"
on public.legacy_import_batch_items for select to authenticated
using (exists (
  select 1 from public.legacy_import_batches b
   where b.id = batch_id
     and public.has_org_role(b.organization_id, array['admin'])
));

create unique index if not exists uq_appointments_org_legacy_local_id
on public.appointments(organization_id, legacy_local_id)
where legacy_local_id is not null;

create or replace function public.import_legacy_appointments(
    p_organization_id uuid,
    p_source_fingerprint text,
    p_source_label text,
    p_rows jsonb
) returns jsonb
language plpgsql
security definer
set search_path = pg_catalog, public, pg_temp
as $$
declare
  v_batch public.legacy_import_batches%rowtype;
  v_item jsonb;
  v_id bigint;
  v_status text;
  v_appointment_id uuid;
  v_existing_outcome text;
  v_inserted integer := 0;
  v_skipped integer := 0;
  v_conflicts integer := 0;
  v_invalid integer := 0;
  v_date date;
  v_created timestamptz;
  v_returned timestamptz;
  v_count integer;
begin
  if auth.uid() is null or not public.has_org_role(p_organization_id, array['admin']) then
    raise exception 'permission_denied' using errcode = '42501';
  end if;
  if p_source_fingerprint is null or length(btrim(p_source_fingerprint)) < 16 then
    raise exception 'source_fingerprint_required';
  end if;
  if jsonb_typeof(p_rows) <> 'array' then raise exception 'rows_must_be_array'; end if;
  v_count := jsonb_array_length(p_rows);
  if v_count < 1 or v_count > 100 then raise exception 'batch_size_must_be_1_to_100'; end if;

  insert into public.legacy_import_batches(
    organization_id, source_fingerprint, source_label, started_by, source_count
  ) values (
    p_organization_id, p_source_fingerprint, coalesce(p_source_label,'SQLite legacy'),
    auth.uid(), v_count
  )
  on conflict (organization_id, source_fingerprint) do update
    set source_count = greatest(public.legacy_import_batches.source_count, excluded.source_count)
  returning * into v_batch;

  for v_item in select value from jsonb_array_elements(p_rows)
  loop
    v_id := null;
    v_appointment_id := null;
    begin
      v_id := (v_item->>'legacy_local_id')::bigint;
      if v_id is null or v_id <= 0 then raise exception 'invalid_legacy_id'; end if;

      -- Preserve the first recorded outcome for each source ID across retries.
      select outcome into v_existing_outcome from public.legacy_import_batch_items
       where batch_id=v_batch.id and legacy_local_id=v_id;
      if found then
        if v_existing_outcome='inserted' then v_inserted := v_inserted + 1;
        elsif v_existing_outcome='already_imported' then v_skipped := v_skipped + 1;
        elsif v_existing_outcome='duplicate_conflict' then v_conflicts := v_conflicts + 1;
        else v_invalid := v_invalid + 1;
        end if;
        continue;
      end if;

      if exists (
        select 1 from public.appointments
         where organization_id=p_organization_id and legacy_local_id=v_id
      ) then
        v_skipped := v_skipped + 1;
        insert into public.legacy_import_batch_items(batch_id,legacy_local_id,outcome,detail)
        values(v_batch.id,v_id,'already_imported','Đã có bản ghi cùng ID nguồn');
        continue;
      end if;

      if coalesce(btrim(v_item->>'patient_code'),'') = ''
         or coalesce(btrim(v_item->>'exam_code'),'') = '' then
        v_invalid := v_invalid + 1;
        insert into public.legacy_import_batch_items(batch_id,legacy_local_id,outcome,detail)
        values(v_batch.id,v_id,'invalid','Thiếu mã bệnh nhân hoặc mã chỉ định')
        on conflict (batch_id,legacy_local_id) do update set outcome=excluded.outcome, detail=excluded.detail;
        continue;
      end if;

      v_status := coalesce(nullif(v_item->>'status',''),'Đã hẹn');
      if v_status not in ('Đã hẹn','Đã trả lịch','Đã trả hẹn') then
        v_invalid := v_invalid + 1;
        insert into public.legacy_import_batch_items(batch_id,legacy_local_id,outcome,detail)
        values(v_batch.id,v_id,'invalid','Trạng thái lịch không được hỗ trợ')
        on conflict (batch_id,legacy_local_id) do update set outcome=excluded.outcome, detail=excluded.detail;
        continue;
      end if;

      v_date := (v_item->>'appointment_date')::date;
      v_created := coalesce(nullif(v_item->>'created_at','')::timestamptz, now());
      v_returned := nullif(v_item->>'returned_at','')::timestamptz;

      begin
        insert into public.appointments(
          organization_id, legacy_local_id, patient_code, patient_name, department,
          exam_code, service_name, injection_status, appointment_date, shift,
          status, created_at, returned_at, created_by, updated_by
        ) values (
          p_organization_id, v_id, v_item->>'patient_code',
          coalesce(v_item->>'patient_name',''), coalesce(v_item->>'department',''),
          v_item->>'exam_code', coalesce(v_item->>'service_name',''),
          coalesce(nullif(v_item->>'injection_status',''),'Chưa xác định'),
          v_date, coalesce(v_item->>'shift',''), v_status, v_created,
          case when v_status in ('Đã trả lịch','Đã trả hẹn') then coalesce(v_returned,v_created) else v_returned end,
          auth.uid(), auth.uid()
        ) returning id into v_appointment_id;

        insert into public.appointment_audit(organization_id,appointment_id,action,note,actor_user_id)
        values(p_organization_id,v_appointment_id,'Nhập dữ liệu cũ',
          'SQLite legacy_local_id=' || v_id::text,auth.uid());

        v_inserted := v_inserted + 1;
        insert into public.legacy_import_batch_items(batch_id,legacy_local_id,outcome,appointment_id)
        values(v_batch.id,v_id,'inserted',v_appointment_id)
        on conflict (batch_id,legacy_local_id) do update
          set outcome=excluded.outcome, appointment_id=excluded.appointment_id, detail='';
      exception when unique_violation then
        v_conflicts := v_conflicts + 1;
        insert into public.legacy_import_batch_items(batch_id,legacy_local_id,outcome,detail)
        values(v_batch.id,v_id,'duplicate_conflict','Trùng khóa lịch đang hẹn trong tổ chức')
        on conflict (batch_id,legacy_local_id) do update
          set outcome=excluded.outcome, detail=excluded.detail;
      end;
    exception when others then
      if v_id is null then
        -- Invalid IDs cannot be safely keyed for resumable per-row reporting.
        raise exception 'invalid_legacy_row_id';
      end if;
      v_invalid := v_invalid + 1;
      insert into public.legacy_import_batch_items(batch_id,legacy_local_id,outcome,detail)
      values(v_batch.id,v_id,'invalid','Bản ghi không hợp lệ hoặc thiếu trường bắt buộc')
      on conflict (batch_id,legacy_local_id) do update set outcome=excluded.outcome, detail=excluded.detail;
    end;
  end loop;

  -- Recompute from the idempotent per-source ledger. Retrying a batch must
  -- never inflate cumulative counters.
  update public.legacy_import_batches b
     set inserted_count = (select count(*) from public.legacy_import_batch_items i
                            where i.batch_id=b.id and i.outcome='inserted'),
         skipped_count = (select count(*) from public.legacy_import_batch_items i
                           where i.batch_id=b.id and i.outcome='already_imported'),
         conflict_count = (select count(*) from public.legacy_import_batch_items i
                            where i.batch_id=b.id and i.outcome in ('duplicate_conflict','invalid')),
         finished_at = now()
   where b.id=v_batch.id;

  return jsonb_build_object(
    'batch_id',v_batch.id,'source_count',v_count,'inserted',v_inserted,
    'already_imported',v_skipped,'duplicate_conflicts',v_conflicts,
    'invalid',v_invalid
  );
end;
$$;

revoke all on function public.import_legacy_appointments(uuid,text,text,jsonb) from public, anon;
grant execute on function public.import_legacy_appointments(uuid,text,text,jsonb) to authenticated;
