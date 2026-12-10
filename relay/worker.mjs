const ttlMs = 30 * 60 * 1000;
const maxCiphertext = 16 * 1024 * 1024 + 4096;
const idPattern = /^[a-f0-9]{32}$/;
const tokenPattern = /^[a-f0-9]{64}$/;
const json = (value, status = 200) => Response.json(value, { status });
const failure = (status) => new Response(null, { status });

function randomToken() {
  return Array.from(crypto.getRandomValues(new Uint8Array(32)),
    byte => byte.toString(16).padStart(2, '0')).join('');
}

function bearer(request) {
  return request.headers.get('Authorization')?.match(/^Bearer (\S+)$/)?.[1] ?? '';
}

function matches(value, expected) {
  if (typeof expected !== 'string' || value.length !== expected.length) return false;
  let difference = 0;
  for (let i = 0; i < value.length; i++) difference |= value.charCodeAt(i) ^ expected.charCodeAt(i);
  return difference === 0;
}

async function boundedBody(request) {
  if (!request.body) return null;
  let size = 0;
  const chunks = [];
  const reader = request.body.getReader();
  try {
    while (true) {
      const { value, done } = await reader.read();
      if (done) break;
      size += value.byteLength;
      if (size > maxCiphertext) {
        await reader.cancel();
        return null;
      }
      chunks.push(value);
    }
  } finally { reader.releaseLock(); }
  if (size < 31) return null;
  const bytes = new Uint8Array(size);
  let offset = 0;
  for (const chunk of chunks) {
    bytes.set(chunk, offset);
    offset += chunk.byteLength;
  }
  return bytes;
}

export default {
  async fetch(request, env) {
    const url = new URL(request.url);
    const origin = request.headers.get('Origin');
    const headers = new Headers({ 'Cache-Control': 'no-store', 'Referrer-Policy': 'no-referrer' });
    if (origin && origin !== env.PAGES_ORIGIN && origin !== env.DESKTOP_ORIGIN)
      return failure(403);
    if (origin) {
      headers.set('Access-Control-Allow-Origin', origin);
      headers.set('Vary', 'Origin');
      headers.set('Access-Control-Allow-Methods', 'GET, PUT, DELETE, OPTIONS');
      headers.set('Access-Control-Allow-Headers', 'Authorization, Content-Type');
    }

    try {
      let response;
      if (request.method === 'OPTIONS' && origin) response = failure(204);
      else if (url.pathname === '/sessions' && request.method === 'POST') {
        if (origin || !tokenPattern.test(env.ADMIN_KEY ?? '') || !matches(bearer(request), env.ADMIN_KEY))
          response = failure(403);
        else {
          const id = crypto.randomUUID().replaceAll('-', '');
          const stub = env.SESSIONS.get(env.SESSIONS.idFromName(id));
          response = await stub.fetch('https://session.local/create/' + id, { method: 'POST' });
        }
      } else {
        const route = /^\/sessions\/([a-f0-9]{32})\/(outgoing|incoming|status)$/.exec(url.pathname);
        if (!route) response = failure(404);
        else if (!tokenPattern.test(bearer(request))) response = failure(401);
        else {
          const stub = env.SESSIONS.get(env.SESSIONS.idFromName(route[1]));
          response = await stub.fetch(new Request('https://session.local/' + route[2], request));
        }
      }
      for (const [key, value] of response.headers) headers.set(key, value);
      return new Response(response.body, { status: response.status, headers });
    } catch {
      return new Response(null, { status: 503, headers });
    }
  }
};

export class TransferSession {
  constructor(context, env) {
    this.context = context;
    this.storage = context.storage;
    this.files = env.FILES;
  }

  async fetch(request) {
    const path = new URL(request.url).pathname;
    if (request.method === 'POST' && path.startsWith('/create/')) {
      const id = path.slice(8);
      if (!idPattern.test(id)) return failure(404);
      return this.context.blockConcurrencyWhile(async () => {
        if (await this.storage.get('session')) return failure(409);
        const session = {
          id, desktop: randomToken(), phone: randomToken(), expiresAt: Date.now() + ttlMs
        };
        await this.storage.setAlarm(session.expiresAt);
        await this.storage.put('session', session);
        return json(session, 201);
      });
    }

    const session = await this.storage.get('session');
    if (!session || Date.now() >= session.expiresAt) return failure(410);
    const token = bearer(request);
    const role = matches(token, session.desktop) ? 'desktop' : matches(token, session.phone) ? 'phone' : null;
    if (!role) return failure(403);
    const recipient = role === 'desktop' ? 'phone' : 'desktop';
    if (path === '/status' && request.method === 'GET')
      return json({ outgoing: await this.storage.get(role) ?? 'empty', incoming: await this.storage.get(recipient) ?? 'empty' });

    if (path === '/outgoing' && request.method === 'PUT') {
      if (request.headers.get('Content-Type') !== 'application/octet-stream') return failure(415);
      const bytes = await boundedBody(request);
      if (!bytes) return failure(413);
      return this.context.blockConcurrencyWhile(async () => {
        if (Date.now() >= session.expiresAt) return failure(410);
        if (await this.storage.get(role)) return failure(409);
        await this.files.put(session.id + '/' + role, bytes);
        await this.storage.put(role, 'ready');
        return failure(201);
      });
    }

    const key = session.id + '/' + recipient;
    if (path === '/incoming' && request.method === 'GET') {
      if (await this.storage.get(recipient) !== 'ready') return failure(404);
      const file = await this.files.get(key);
      return file ? new Response(file.body, { headers: { 'Content-Type': 'application/octet-stream' } }) : failure(404);
    }
    if (path === '/incoming' && request.method === 'DELETE') {
      return this.context.blockConcurrencyWhile(async () => {
        if (Date.now() >= session.expiresAt) return failure(410);
        const state = await this.storage.get(recipient);
        if (state === 'received') return failure(204);
        if (state !== 'ready') return failure(404);
        await this.files.delete(key);
        await this.storage.put(recipient, 'received');
        return failure(204);
      });
    }
    return failure(405);
  }

  async alarm() {
    const session = await this.storage.get('session');
    if (session) await this.files.delete([session.id + '/desktop', session.id + '/phone']);
    await this.storage.deleteAll();
  }
}
