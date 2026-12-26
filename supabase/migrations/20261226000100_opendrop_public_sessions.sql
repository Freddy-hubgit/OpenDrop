-- Anonymous creation is opt-in in the Edge Function. Quotas are enforced
-- transactionally here, independently of function instances or IP headers.
begin;

create table if not exists public.opendrop_public_session_issuance (
  session_id text primary key check (session_id ~ '^[0-9a-f]{32}$'),
  created_at timestamptz not null default now()
);
create index if not exists opendrop_public_session_issuance_created
  on public.opendrop_public_session_issuance (created_at);
alter table public.opendrop_public_session_issuance enable row level security;
revoke all on public.opendrop_public_session_issuance from public, anon, authenticated;
grant select, insert, delete on public.opendrop_public_session_issuance to service_role;

create or replace function public.opendrop_create_public_session(
  p_id text, p_desktop_hash text, p_phone_hash text
) returns jsonb
language plpgsql
security invoker
set search_path = ''
as $$
declare
  issued_at timestamptz;
  expiry timestamptz;
begin
  if p_id is null or p_id !~ '^[0-9a-f]{32}$'
      or p_desktop_hash is null or p_desktop_hash !~ '^[0-9a-f]{64}$'
      or p_phone_hash is null or p_phone_hash !~ '^[0-9a-f]{64}$'
      or p_desktop_hash = p_phone_hash then
    raise exception 'Invalid session';
  end if;

  -- One lock across all relay instances. Checking and inserting happen in
  -- the same transaction, so concurrent requests cannot exceed the quota.
  perform pg_catalog.pg_advisory_xact_lock(173214, 184);
  issued_at := pg_catalog.clock_timestamp();
  delete from public.opendrop_public_session_issuance
    where created_at <= issued_at - interval '30 days';

  -- Conservative shared quotas for the initial public free-tier deployment.
  -- Expired/deleted transfer rows do not refund the issuance quota.
  if (select count(*) from public.opendrop_public_session_issuance
       where created_at > issued_at - interval '24 hours') >= 12
     or (select count(*) from public.opendrop_public_session_issuance) >= 100
     or (select count(*) from public.opendrop_public_session_issuance l
         join public.opendrop_transfer_sessions s on s.id = l.session_id
         where not (s.desktop_state = 'received' and s.phone_state = 'received')) >= 4 then
    return null;
  end if;

  expiry := issued_at + interval '30 minutes';
  insert into public.opendrop_transfer_sessions
    (id, desktop_hash, phone_hash, expires_at)
    values (p_id, p_desktop_hash, p_phone_hash, expiry);
  insert into public.opendrop_public_session_issuance (session_id, created_at)
    values (p_id, issued_at);
  return jsonb_build_object('expiresAt',
    floor(extract(epoch from expiry) * 1000)::bigint);
end;
$$;

revoke all on function public.opendrop_create_public_session(text, text, text)
  from public, anon, authenticated;
grant execute on function public.opendrop_create_public_session(text, text, text)
  to service_role;

commit;
