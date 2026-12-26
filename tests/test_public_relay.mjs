// Test the real Edge Function with mocked Supabase REST/RPC.
// Run: node --disable-warning=ExperimentalWarning tests/test_public_relay.mjs
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { stripTypeScriptTypes } from 'node:module';

const source = stripTypeScriptTypes(readFileSync(new URL('../supabase/functions/opendrop-relay/index.ts', import.meta.url), 'utf8'));
const env = { SUPABASE_URL: 'https://test.invalid', SUPABASE_SERVICE_ROLE_KEY: 'test-service-role',
  OPENDROP_ADMIN_KEY: 'a'.repeat(64), OPENDROP_CLEANUP_KEY: 'b'.repeat(64), OPENDROP_PUBLIC_SESSIONS: 'true' };
let handler, calls, rpcResult;
function setup(enabled) {
  calls = [];
  rpcResult = { expiresAt: Date.now() + 1800000 };
  const Deno = { env: { get: key => key === 'OPENDROP_PUBLIC_SESSIONS' ? enabled : env[key] },
    serve: fn => { handler = fn; } };
  const fetch = async (url, options) => {
    calls.push({ url, options });
    if (url.endsWith('/rpc/opendrop_create_public_session')) return Response.json(rpcResult);
    if (url.endsWith('/rest/v1/opendrop_transfer_sessions')) return new Response(null, { status: 201 });
    throw new Error('Unexpected mocked fetch ' + url);
  };
  new Function('Deno', 'fetch', source)(Deno, fetch);
}
const request = (path, headers = {}, body) => handler(new Request('https://test.invalid/functions/v1/opendrop-relay' + path,
  { method: 'POST', headers, body }));
setup('false');
assert.equal((await request('/sessions/public')).status, 503);
assert.equal(calls.length, 0);
setup('true');
assert.equal((await request('/sessions/public', { Origin: 'http://127.0.0.1:5180' })).status, 403);
assert.equal((await request('/sessions/public', { Authorization: 'Bearer test' })).status, 403);
assert.equal((await request('/sessions/public', {}, 'not expected')).status, 403);
assert.equal(calls.length, 0);
const response = await request('/sessions/public');
assert.equal(response.status, 201);
const session = await response.json();
assert.match(session.id, /^[a-f0-9]{32}$/);
assert.match(session.desktop, /^[a-f0-9]{64}$/);
assert.match(session.phone, /^[a-f0-9]{64}$/);
assert.notEqual(session.desktop, session.phone);
assert.equal(session.expiresAt, rpcResult.expiresAt);
assert.equal(calls.length, 1);
const req = JSON.parse(calls[0].options.body);
assert.deepEqual(Object.keys(req).sort(), ['p_desktop_hash', 'p_id', 'p_phone_hash']);
assert.equal(req.p_id, session.id);
const hash = async value => Buffer.from(await crypto.subtle.digest('SHA-256', new TextEncoder().encode(value))).toString('hex');
assert.equal(req.p_desktop_hash, await hash(session.desktop));
assert.equal(req.p_phone_hash, await hash(session.phone));
assert.equal(calls[0].options.headers.get('Authorization'), 'Bearer test-service-role');
rpcResult = null;
assert.equal((await request('/sessions/public')).status, 429);
rpcResult = { expiresAt: 0 };
assert.equal((await request('/sessions/public')).status, 503);
assert.equal((await request('/sessions')).status, 403);
assert.equal((await request('/sessions', { Authorization: 'Bearer ' + env.OPENDROP_ADMIN_KEY })).status, 201);
assert.equal((await request('/sessions', { Authorization: 'Bearer ' + env.OPENDROP_ADMIN_KEY, Origin: 'http://127.0.0.1:5180' })).status, 403);
assert.equal((await request('/cleanup')).status, 403);
console.log('Public relay tests passed (mocked Supabase API)');

// Actual bounded upload reader: accepts the exact storage limit,
// rejects declared and streamed oversize without a DB mutation.
const bounded = new Function('Deno', 'fetch', source + '\nreturn boundedBody;')(
  { env: { get: k => env[k] }, serve: () => {} }, () => { throw Error('unexpected network') });
const limit = 50_000_000;
const uploadRequest = (body, length) => new Request('https://test.invalid/upload', {
  method: 'PUT', body, headers: length === undefined ? {} : { 'Content-Length': String(length) }
});
assert.equal((await bounded(uploadRequest(new Uint8Array(limit), limit)))?.length, limit);
assert.equal(await bounded(uploadRequest(new Uint8Array(31), limit + 1)), null);
assert.equal(await bounded(uploadRequest(new Uint8Array(32), 31)), null);
assert.equal(await bounded(uploadRequest(new Uint8Array(30), 30)), null);
console.log('50 MB upload boundary tests passed');
