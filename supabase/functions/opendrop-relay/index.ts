const ttlMs = 30 * 60 * 1000;
// Free-plan storage limit is 50 MB including the encrypted envelope.
// Envelope: 12-byte IV + 16-byte GCM tag + 2-byte length + up to 1024 bytes filename.
const maxCiphertext = 50_000_000;
const maxFileBytes = maxCiphertext - 1054;
const tokenPattern = /^[a-f0-9]{64}$/;
const pagesOrigin = "https://freddy-hubgit.github.io";
const desktopOrigin = "http://127.0.0.1:5180";
const table = "/rest/v1/opendrop_transfer_sessions";
const bucket = "/storage/v1/object/opendrop-private-transfers";
const endpoint = Deno.env.get("SUPABASE_URL");
const serviceKey = Deno.env.get("SUPABASE_SERVICE_ROLE_KEY");
const adminKey = Deno.env.get("OPENDROP_ADMIN_KEY");
const cleanupKey = Deno.env.get("OPENDROP_CLEANUP_KEY");
const publicSessions = Deno.env.get("OPENDROP_PUBLIC_SESSIONS") === "true";
const encoder = new TextEncoder();
const empty = (status: number) => new Response(null, { status });
const hex = (bytes: Uint8Array) => Array.from(bytes, v => v.toString(16).padStart(2, "0")).join("");
const randomToken = () => hex(crypto.getRandomValues(new Uint8Array(32)));
const hash = async (value: string) => hex(new Uint8Array(await crypto.subtle.digest("SHA-256", encoder.encode(value))));

function matches(value: string, expected?: string) {
  if (!expected || value.length !== expected.length) return false;
  let difference = 0;
  for (let i = 0; i < value.length; i++) difference |= value.charCodeAt(i) ^ expected.charCodeAt(i);
  return difference === 0;
}

async function service(path: string, method = "GET", body?: unknown, binary = false) {
  const headers = new Headers({ apikey: serviceKey!, Authorization: "Bearer " + serviceKey });
  if (body !== undefined) headers.set("Content-Type", binary ? "application/octet-stream" : "application/json");
  if (method === "PATCH") headers.set("Prefer", "return=representation");
  return await fetch(endpoint + path, {
    method, headers, body: body === undefined ? undefined : binary ? body as Uint8Array : JSON.stringify(body),
    redirect: "error", signal: AbortSignal.timeout(binary || path.startsWith("/storage/v1/object/") ? 120000 : 20000)
  });
}

async function checked(response: Promise<Response>) {
  const result = await response;
  if (!result.ok) throw new Error("Supabase request failed: " + result.status);
  return result;
}

async function boundedBody(request: Request) {
  if (!request.body) return null;
  const reader = request.body.getReader();
  // One bounded buffer instead of holding both all input chunks and a copy.
  let length = 0;
  let result: Uint8Array | undefined;
  try {
    const declared = request.headers.get("Content-Length");
    const capacity = declared === null ? maxCiphertext : Number(declared);
    if (!Number.isSafeInteger(capacity) || capacity < 31 || capacity > maxCiphertext) {
      await reader.cancel();
      return null;
    }
    result = new Uint8Array(capacity);
    while (true) {
      const { value, done } = await reader.read();
      if (done) break;
      if (length + value.byteLength > capacity) {
        await reader.cancel();
        return null;
      }
      result.set(value, length);
      length += value.byteLength;
    }
    if (length < 31 || (declared !== null && length !== capacity)) return null;
    return result.subarray(0, length);
  } finally { reader.releaseLock(); }
}

async function removeObjects(prefixes: string[]) {
  await checked(service(bucket, "DELETE", { prefixes }));
}

async function cleanup() {
  // Allow an in-flight storage request to settle before the expiry sweep.
  const before = encodeURIComponent(new Date(Date.now() - 60000).toISOString());
  const rows = await (await checked(service(table + "?select=id&expires_at=lt." + before + "&limit=100"))).json();
  if (rows.length === 0) return empty(204);
  const ids = rows.map((row: { id: string }) => row.id);
  await removeObjects(ids.flatMap((id: string) => [id + "/desktop", id + "/phone"]));
  await checked(service(table + "?id=in.(" + ids.join(",") + ")", "DELETE"));
  return empty(204);
}

async function dispatch(request: Request, path: string, origin: string | null) {
  const token = request.headers.get("Authorization")?.match(/^Bearer (\S+)$/)?.[1] ?? "";
  if (request.method === "OPTIONS" && origin) return empty(204);
  if (!endpoint || !serviceKey || !tokenPattern.test(adminKey ?? "")) return empty(503);

  if (path === "/cleanup" && request.method === "POST")
    return !origin && tokenPattern.test(cleanupKey ?? "") && matches(token, cleanupKey) ? cleanup() : empty(403);

  if (path === "/sessions" && request.method === "POST") {
    if (origin || !matches(token, adminKey)) return empty(403);
    const id = crypto.randomUUID().replaceAll("-", "");
    const desktop = randomToken(), phone = randomToken();
    const expiresAt = Date.now() + ttlMs;
    await checked(service(table, "POST", {
      id, desktop_hash: await hash(desktop), phone_hash: await hash(phone),
      expires_at: new Date(expiresAt).toISOString()
    }));
    return Response.json({ id, desktop, phone, expiresAt }, { status: 201 });
  }

  if (path === "/sessions/public" && request.method === "POST") {
    // Native desktop requests require no shared secret. Browser origins are
    // rejected here; this is not authentication (arbitrary HTTP clients can
    // still call this endpoint), so the database must enforce global quotas.
    if (!publicSessions) return empty(503);
    if (origin || token || (request.body !== null && request.headers.get("Content-Length") !== "0")) return empty(403);
    const id = crypto.randomUUID().replaceAll("-", "");
    const desktop = randomToken(), phone = randomToken();
    const result = await (await checked(service("/rest/v1/rpc/opendrop_create_public_session", "POST", {
      p_id: id, p_desktop_hash: await hash(desktop), p_phone_hash: await hash(phone)
    }))).json();
    if (result === null) return new Response(null, { status: 429, headers: { "Retry-After": "1800" } });
    if (!Number.isSafeInteger(result?.expiresAt) || result.expiresAt <= Date.now() ||
        result.expiresAt > Date.now() + ttlMs + 60000) return empty(503);
    return Response.json({ id, desktop, phone, expiresAt: result.expiresAt }, { status: 201 });
  }

  const route = /^\/sessions\/([a-f0-9]{32})\/(outgoing|incoming|status)$/.exec(path);
  if (!route) return empty(404);
  if (!tokenPattern.test(token)) return empty(401);
  const [, id, action] = route;
  const rowPath = table + "?id=eq." + id;
  const rows = await (await checked(service(rowPath))).json();
  const row = rows[0];
  if (!row || Date.parse(row.expires_at) <= Date.now()) return empty(410);
  const digest = await hash(token);
  const role = matches(digest, row.desktop_hash) ? "desktop" : matches(digest, row.phone_hash) ? "phone" : null;
  if (!role) return empty(403);
  const other = role === "desktop" ? "phone" : "desktop";
  const sendState = role + "_state", receiveState = other + "_state";

  if (action === "status" && request.method === "GET")
    return Response.json({ outgoing: row[sendState], incoming: row[receiveState], maxFileBytes });
  if (action === "outgoing" && request.method === "PUT") {
    if (request.headers.get("Content-Type") !== "application/octet-stream") return empty(415);
    if (row[sendState] !== "empty") return empty(409);
    const data = await boundedBody(request);
    if (!data) return empty(413);
    const open = "&expires_at=gt." + encodeURIComponent(new Date().toISOString());
    const claimed = await (await checked(service(rowPath + open + "&" + sendState + "=eq.empty",
      "PATCH", { [sendState]: "uploading" }))).json();
    if (claimed.length !== 1) return empty(409);
    try {
      await checked(service(bucket + "/" + id + "/" + role, "POST", data, true));
      await checked(service(rowPath, "PATCH", { [sendState]: "ready" }));
    } catch (error) {
      await service(rowPath + "&" + sendState + "=eq.uploading", "PATCH", { [sendState]: "failed" });
      throw error;
    }
    return empty(201);
  }
  const object = id + "/" + other;
  if (action === "incoming" && request.method === "GET") {
    if (row[receiveState] !== "ready") return empty(404);
    const file = await service("/storage/v1/object/authenticated/opendrop-private-transfers/" + object);
    if (file.status === 404) return empty(404);
    if (!file.ok) throw new Error("Download failed: " + file.status);
    return new Response(file.body, { headers: { "Content-Type": "application/octet-stream" } });
  }
  if (action === "incoming" && request.method === "DELETE") {
    if (row[receiveState] === "received") return empty(204);
    if (row[receiveState] !== "ready") return empty(404);
    await removeObjects([object]);
    await checked(service(rowPath, "PATCH", { [receiveState]: "received" }));
    return empty(204);
  }
  return empty(405);
}

Deno.serve(async request => {
  const origin = request.headers.get("Origin");
  if (origin && origin !== pagesOrigin && origin !== desktopOrigin) return empty(403);
  const headers = new Headers({ "Cache-Control": "no-store", "Referrer-Policy": "no-referrer" });
  if (origin) {
    headers.set("Access-Control-Allow-Origin", origin);
    headers.set("Access-Control-Allow-Methods", "GET, PUT, DELETE, OPTIONS");
    headers.set("Access-Control-Allow-Headers", "Authorization, Content-Type");
    headers.set("Vary", "Origin");
  }

  try {
    const path = new URL(request.url).pathname.replace(/^(?:\/functions\/v1)?\/opendrop-relay(?=\/|$)/, "");
    const response = await dispatch(request, path, origin);
    for (const [name, value] of response.headers) headers.set(name, value);
    return new Response(response.body, { status: response.status, headers });
  } catch (error) {
    console.error(error instanceof Error ? error.message : "OpenDrop service failed");
    return new Response(null, { status: 503, headers });
  }
});

