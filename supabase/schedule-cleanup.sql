create extension if not exists pg_cron;
create extension if not exists pg_net;

select cron.schedule(
  'opendrop-expired-transfers',
  '*/5 * * * *',
  $job$
    select net.http_post(
      url := (select decrypted_secret from vault.decrypted_secrets where name = 'opendrop_relay_url') || '/cleanup',
      headers := jsonb_build_object('Authorization', 'Bearer ' ||
        (select decrypted_secret from vault.decrypted_secrets where name = 'opendrop_cleanup_key')),
      timeout_milliseconds := 20000
    )
  $job$
);
