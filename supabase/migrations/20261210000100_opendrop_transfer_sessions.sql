create table if not exists public.opendrop_transfer_sessions (
  id text primary key check (id ~ '^[0-9a-f]{32}$'),
  desktop_hash text not null,
  phone_hash text not null,
  expires_at timestamptz not null,
  desktop_state text not null default 'empty'
    check (desktop_state in ('empty', 'uploading', 'ready', 'received', 'failed')),
  phone_state text not null default 'empty'
    check (phone_state in ('empty', 'uploading', 'ready', 'received', 'failed'))
);
create index if not exists opendrop_transfer_expiry on public.opendrop_transfer_sessions (expires_at);
alter table public.opendrop_transfer_sessions enable row level security;
revoke all on public.opendrop_transfer_sessions from public, anon, authenticated;
grant select, insert, update, delete on public.opendrop_transfer_sessions to service_role;
