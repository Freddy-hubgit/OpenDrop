import assert from 'node:assert/strict';
import test from 'node:test';
import worker, { TransferSession } from './worker.mjs';

function environment() {
  const values = new Map(), objects = new Map(), instances = new Map();
  let activeAlarm;
  const FILES = {
    async put(key, data) { objects.set(key, data); },
    async get(key) {
      const data = objects.get(key);
      return data ? { body: data } : null;
    },
    async delete(keys) {
      for (const key of [keys].flat()) objects.delete(key);
    }
  };
  const env = {
    FILES,
    ADMIN_KEY: 'a'.repeat(64),
    DESKTOP_ORIGIN: 'http://127.0.0.1:5180',
    PAGES_ORIGIN: 'https://freddy-hubgit.github.io',
    SESSIONS: {
      idFromName: id => id,
      get(id) {
        if (!instances.has(id)) {
          let queue = Promise.resolve();
          const session = new TransferSession({
            storage: {
              get: async key => values.get(key),
              put: async (key, value) => values.set(key, value),
              setAlarm: async time => { activeAlarm = time; },
              deleteAll: async () => values.clear()
            },
            blockConcurrencyWhile(action) {
              const promise = queue.then(action);
              queue = promise.catch(() => {});
              return promise;
            }
          }, env);
          instances.set(id, { session, fetch: (url, init) => session.fetch(new Request(url, init)) });
        }
        return instances.get(id);
      }
    }
  };
  const request = (path, method, token, body, origin) => {
    const headers = { Authorization: 'Bearer ' + token };
    if (body) headers['Content-Type'] = 'application/octet-stream';
    if (origin) headers.Origin = origin;
    return worker.fetch(new Request('https://relay.example' + path, { method, headers, body }), env);
  };
  return { env, request, objects, instances, values, activeAlarm: () => activeAlarm };
}

test('authorized encrypted delivery in both directions, then deletion and expiry', async () => {
  const { env, request, objects, instances, values, activeAlarm } = environment();
  assert.equal((await request('/sessions', 'POST', 'x'.repeat(64))).status, 403);
  assert.equal((await request('/sessions', 'POST', env.ADMIN_KEY, null, env.PAGES_ORIGIN)).status, 403);
  const created = await request('/sessions', 'POST', env.ADMIN_KEY);
  assert.equal(created.status, 201);
  const session = await created.json();
  assert.equal(activeAlarm(), session.expiresAt);
  const base = '/sessions/' + session.id;
  assert.equal((await request(base + '/status', 'GET', 'b'.repeat(64))).status, 403);
  assert.equal((await request(base + '/status', 'GET', session.phone, null, 'https://other.example')).status, 403);
  const preflight = await request(base + '/incoming', 'OPTIONS', session.phone, null, env.PAGES_ORIGIN);
  assert.equal(preflight.status, 204);
  assert.equal(preflight.headers.get('Access-Control-Allow-Origin'), env.PAGES_ORIGIN);

  const key = await crypto.subtle.generateKey({ name: 'AES-GCM', length: 256 }, false, ['encrypt', 'decrypt']);
  for (const [from, to] of [['desktop', 'phone'], ['phone', 'desktop']]) {
    const plain = new TextEncoder().encode('Private transfer from ' + from);
    const iv = crypto.getRandomValues(new Uint8Array(12));
    const algorithm = { name: 'AES-GCM', iv, additionalData: new TextEncoder().encode(session.id + '/' + from) };
    const encrypted = new Uint8Array(await crypto.subtle.encrypt(algorithm, key, plain));
    assert.notDeepEqual(encrypted, plain);
    const writes = await Promise.all([
      request(base + '/outgoing', 'PUT', session[from], encrypted),
      request(base + '/outgoing', 'PUT', session[from], encrypted)
    ]);
    assert.deepEqual(writes.map(r => r.status).sort(), [201, 409]);
    assert.deepEqual(objects.get(session.id + '/' + from), encrypted);
    assert.equal((await request(base + '/incoming', 'GET', session[from])).status, 404);
    const download = await request(base + '/incoming', 'GET', session[to], null, env.PAGES_ORIGIN);
    assert.equal(download.status, 200);
    assert.deepEqual(new Uint8Array(await crypto.subtle.decrypt(algorithm, key, await download.arrayBuffer())), plain);
    assert.equal((await request(base + '/incoming', 'DELETE', session[to])).status, 204);
    assert.equal((await request(base + '/incoming', 'DELETE', session[to])).status, 204);
    assert.equal(objects.has(session.id + '/' + from), false);
    assert.equal((await request(base + '/outgoing', 'PUT', session[from], encrypted)).status, 409);
  }
  objects.set(session.id + '/desktop', new Uint8Array(32));
  values.get('session').expiresAt = Date.now() - 1;
  assert.equal((await request(base + '/status', 'GET', session.phone)).status, 410);
  await instances.get(session.id).session.alarm();
  assert.equal(objects.size, 0);
  assert.equal(values.size, 0);
});
