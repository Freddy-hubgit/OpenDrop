const inline = Boolean(document.getElementById('online-transfer-panel'));
const get = id => document.getElementById(inline ? 'online-' + id : id);
const onlineQrDisclosure = inline ? createQrDisclosure(get('qr-tile'), get('qr-toggle')) : null;
const legacyMaxFile = 16 * 1024 * 1024;
const maxFile = 50_000_000 - 1054;
const tokenPattern = /^[a-f0-9]{64}$/;
const encoder = new TextEncoder();
const decoder = new TextDecoder('utf-8', { fatal: true });
const onDesktop = location.hostname === '127.0.0.1';
let session;
let key;
let pollTimer;
let sending = false;
let downloaded = false;
let confirming = false;
let receivedFile;
let receivedPayload;
let locallySaved = false;
let saving = false;
const pendingHistory = new Map();

async function recordHistory(isOutgoing, file) {
  if (!onDesktop) return;
  pendingHistory.set(isOutgoing, file);
  try {
    const response = await fetch('/owner/online/receipt', {
      method: 'POST', keepalive: true,
      headers: { 'X-OpenDrop-UI': 'nearby', 'Content-Type': 'application/json' },
      body: JSON.stringify({ sessionId: session.id, name: file.name, bytes: file.bytes, isOutgoing })
    });
    if (response.ok || response.status === 400) pendingHistory.delete(isOutgoing);
  } catch {
    // A temporary local connection failure is retried in the next status poll.
  }
}

function bytes(hex) {
  return Uint8Array.from(hex.match(/../g), pair => parseInt(pair, 16));
}

async function start({ relay, id, token, secret, expiresAt }, role) {
  const endpoint = new URL(relay);
  if (endpoint.protocol !== 'https:' || endpoint.username || endpoint.password || endpoint.search || endpoint.hash ||
      !['/', '/functions/v1/opendrop-relay'].includes(endpoint.pathname) ||
      !/^[a-f0-9]{32}$/.test(id ?? '') || !tokenPattern.test(token ?? '') ||
      !tokenPattern.test(secret ?? '') || !Number.isSafeInteger(expiresAt) || expiresAt <= Date.now()) {
    throw new Error('Ungültige oder abgelaufene Einladung.');
  }
  key = await crypto.subtle.importKey('raw', bytes(secret), 'AES-GCM', false, ['encrypt', 'decrypt']);
  session = { baseUrl: endpoint.href.replace(/\/$/, ''), id, token, role, expiresAt, maxFileBytes: legacyMaxFile };
  get('status').textContent = 'Einladung gültig bis ' + new Date(expiresAt).toLocaleTimeString('de-DE', {
    hour: '2-digit', minute: '2-digit'
  }) + '.';
  get('transfer').hidden = false;
  void poll();
}

function request(path, method = 'GET', body) {
  const headers = { Authorization: 'Bearer ' + session.token };
  if (body) headers['Content-Type'] = 'application/octet-stream';
  return fetch(session.baseUrl + '/sessions/' + session.id + '/' + path, {
    method, headers, body, cache: 'no-store', redirect: 'error', signal: AbortSignal.timeout(path === "status" ? 15000 : 120000)
  });
}

async function poll() {
  clearTimeout(pollTimer);
  if (!session) return;
  for (const [direction, file] of pendingHistory) void recordHistory(direction, file);
  if (Date.now() >= session.expiresAt) {
    onlineQrDisclosure?.setAvailable(false);
    get('status').textContent = 'Die Einladung ist abgelaufen.';
    get('send-button').disabled = true;
    get('receive').disabled = true;
    return;
  }
  try {
    const response = await request('status');
    if (!response.ok) throw new Error();
    const status = await response.json();
    session.maxFileBytes = Number.isSafeInteger(status.maxFileBytes) && status.maxFileBytes > 0
      ? Math.min(maxFile, status.maxFileBytes) : legacyMaxFile;
    get('send-button').disabled = sending || status.outgoing !== 'empty';
    if (status.outgoing === 'ready') get('send-status').textContent = 'Gesendet. Warte auf den Empfänger.';
    if (status.outgoing === 'failed') get('send-status').textContent = 'Der Upload ist fehlgeschlagen. Erstelle eine neue Einladung.';
    if (status.outgoing === 'received') get('send-status').textContent = 'Empfang bestätigt. Online-Kopie gelöscht.';
    if (!downloaded) {
      get('receive').disabled = status.incoming !== 'ready';
      get('receive-status').textContent = status.incoming === 'ready' ? 'Eine Datei ist verfügbar.'
        : status.incoming === 'received' ? 'Die Datei wurde bereits abgerufen.' : 'Warte auf eine Datei …';
    }
  } catch {
    get('receive').disabled = true;
    if (!downloaded) get('receive-status').textContent = 'Onlinedienst nicht erreichbar. Erneuter Versuch …';
  } finally { pollTimer = setTimeout(poll, 3500); }
}

function authenticatedContext(role) {
  return encoder.encode(session.id + '/' + role);
}

get('send').addEventListener('submit', async event => {
  event.preventDefault();
  const file = get('file').files[0];
  if (!session || sending || !file) return;
  if (file.size > session.maxFileBytes) {
    get('send-status').textContent = 'Datei zu groß. Aktuelles Limit: ' +
      (session.maxFileBytes / 1_000_000).toLocaleString('de-DE', { maximumFractionDigits: 2 }) + ' MB.';
    return;
  }
  const name = encoder.encode(file.name);
  if (name.length === 0 || name.length > 1024) {
    get('send-status').textContent = 'Der Dateiname ist zu lang oder leer.';
    return;
  }
  sending = true;
  get('send-button').disabled = true;
  get('send-status').textContent = 'Datei wird verschlüsselt und hochgeladen …';
  try {
    const clear = new Uint8Array(2 + name.length + file.size);
    new DataView(clear.buffer).setUint16(0, name.length);
    clear.set(name, 2);
    clear.set(new Uint8Array(await file.arrayBuffer()), 2 + name.length);
    const iv = crypto.getRandomValues(new Uint8Array(12));
    const cipher = await crypto.subtle.encrypt({
      name: 'AES-GCM', iv, additionalData: authenticatedContext(session.role)
    }, key, clear);
    clear.fill(0);
    const envelope = new Blob([iv, cipher]);
    const response = await request('outgoing', 'PUT', envelope);
    if (!response.ok) throw new Error();
    get('send-status').textContent = 'Gesendet. Warte auf den Empfänger.';
    await recordHistory(true, { name: file.name, bytes: file.size });
  } catch {
    get('send-status').textContent = 'Der Upload konnte nicht bestätigt werden.';
  } finally {
    sending = false;
  }
});

get('receive').addEventListener('click', async () => {
  if (downloaded) return;
  downloaded = true;
  get('receive').disabled = true;
  get('receive-status').textContent = 'Datei wird abgerufen und geprüft …';
  try {
    const response = await request('incoming');
    if (!response.ok) throw new Error();
    const data = new Uint8Array(await response.arrayBuffer());
    if (data.length < 31 || data.length > Math.min(50_000_000, session.maxFileBytes + 4096)) throw new Error();
    const sender = session.role === 'desktop' ? 'phone' : 'desktop';
    const clear = await crypto.subtle.decrypt({
      name: 'AES-GCM', iv: data.subarray(0, 12), additionalData: authenticatedContext(sender)
    }, key, data.subarray(12));
    const length = new DataView(clear).getUint16(0);
    if (!length || length > 1024 || length + 2 > clear.byteLength) throw new Error();
    const filename = decoder.decode(new Uint8Array(clear, 2, length))
      .replace(/[\x00-\x1f\x7f<>:"/\\|?*]/g, '_').trim();
    const save = get('save');
    const safeName = (inline ? filename.slice(0, 120).replace(/[. ]+$/, '') : filename) || 'OpenDrop-Datei';
    const name = safeName !== '.' && safeName !== '..' ? safeName : 'OpenDrop-Datei';
    const payload = clear.slice(2 + length);
    if (payload.byteLength > session.maxFileBytes) throw new Error();
    if (inline) receivedPayload = payload;
    else {
      save.download = name;
      save.href = URL.createObjectURL(new Blob([payload], { type: 'application/octet-stream' }));
    }
    receivedFile = { name, bytes: payload.byteLength };
    save.hidden = false;
    get('receive-status').textContent = 'Datei geprüft. Beim Speichern wird die Online-Kopie gelöscht.';
  } catch {
    downloaded = false;
    get('receive-status').textContent = 'Die Datei konnte nicht abgerufen oder geprüft werden.';
    get('receive').disabled = false;
  }
});

get('save').addEventListener('click', async () => {
  if (confirming) return;
  confirming = true;
  saving = true;
  try {
    if (inline && !locallySaved) {
      get('save').disabled = true;
      const response = await fetch('/owner/online/save?sessionId=' + encodeURIComponent(session.id) + '&name=' + encodeURIComponent(receivedFile.name), {
        method: 'POST', headers: { 'X-OpenDrop-UI': 'nearby', 'Content-Type': 'application/octet-stream' },
        body: receivedPayload
      });
      if (!response.ok) throw new Error('Das Speichern im Empfangsordner ist fehlgeschlagen.');
      locallySaved = true;
      receivedPayload.fill(0);
      receivedPayload = null;
    } else if (!inline && receivedFile) void recordHistory(false, receivedFile);
    const response = await request('incoming', 'DELETE');
    if (!response.ok && response.status !== 410) throw new Error();
    get('receive-status').textContent = response.status === 410
      ? 'Einladung abgelaufen. Der Dienst räumt die Online-Kopie automatisch auf.'
      : inline ? 'Datei im Empfangsordner gespeichert. Online-Kopie gelöscht.'
        : 'Datei zum Speichern übergeben. Online-Kopie gelöscht.';
    if (inline) get('save').hidden = true;
  } catch {
    confirming = false;
    if (inline) get('save').disabled = false;
    get('receive-status').textContent = inline && !locallySaved
      ? 'Speichern fehlgeschlagen. Die Online-Kopie bleibt erhalten; bitte erneut versuchen.'
      : 'Die Löschung konnte nicht bestätigt werden. Tippe erneut auf „Datei speichern“.';
  } finally { saving = false; }
});

get('new-session').addEventListener('click', async () => {
  get('new-session').disabled = true;
  get('status').textContent = 'Einladung wird erstellt …';
  try {
    const response = await fetch('/owner/online/session', {
      method: 'POST', headers: { 'X-OpenDrop-UI': 'nearby' }, redirect: 'error'
    });
    const data = await response.json();
    if (!response.ok) throw new Error(data.detail ?? 'Die Einladung konnte nicht erstellt werden.');
    await start(data, 'desktop');
    get('qr').src = 'data:image/png;base64,' + data.qr;
    if (inline) {
      get('copy').disabled = !data.invitation;
      get('copy').onclick = async () => {
        try {
          await navigator.clipboard.writeText(data.invitation);
          get('copy-status').textContent = 'Einladungslink kopiert.';
        } catch { get('copy-status').textContent = 'Link konnte nicht kopiert werden.'; }
      };
    }
    onlineQrDisclosure?.setAvailable(true);
    get('invite').hidden = false;
    get('create').hidden = true;
    if (inline) get('configuration').hidden = true;
  } catch (error) {
    get('status').textContent = error.message || 'Die Einladung konnte nicht erstellt werden.';
    get('new-session').disabled = false;
  }
});

async function configureInline() {
  const panel = get('configuration');
  const form = get('config-form');
  try {
    const response = await fetch('/owner/online/config', { cache: 'no-store' });
    if (!response.ok) throw new Error();
    const config = await response.json();
    get('relay-url').value = config.url ?? '';
    panel.hidden = config.locked;
    panel.open = !config.configured;
    get('create').hidden = !config.configured;
    get('status').textContent = config.configured
      ? (config.automatic ? 'Online-Dienst automatisch ausgewählt. Starte eine Einladung.' : 'Online-Dienst eingerichtet. Starte eine Einladung.')
      : config.locked ? 'Die beim Start vorgegebene Relay-Konfiguration ist ungültig.'
        : 'Richte deinen vorhandenen Online-Dienst ein.';
    form.addEventListener('submit', async event => {
      event.preventDefault();
      const button = form.querySelector('button');
      button.disabled = true;
      const keyInput = get('relay-key');
      try {
        const response = await fetch('/owner/online/config', {
          method: 'POST', headers: { 'X-OpenDrop-UI': 'nearby', 'Content-Type': 'application/json' },
          body: JSON.stringify({ url: get('relay-url').value.trim(), adminKey: keyInput.value.trim() })
        });
        keyInput.value = '';
        if (!response.ok) {
          const error = await response.json();
          get('config-status').textContent = error.message ?? error.detail ?? 'Konfiguration konnte nicht gespeichert werden.';
          return;
        }
        location.reload();
      } catch {
        keyInput.value = '';
        get('config-status').textContent = 'Der lokale OpenDrop-Server ist nicht erreichbar.';
      } finally { button.disabled = false; }
    });
    get('reset').addEventListener('click', () => {
      if (sending || saving || (downloaded && !locallySaved)) {
        get('status').textContent = 'Schließe zuerst die laufende Dateiübertragung ab.';
        return;
      }
      if (window.confirm('Neue Einladung erstellen? Die alte Sitzung läuft spätestens nach 30 Minuten ab.')) location.reload();
    });
  } catch {
    get('status').textContent = 'Die Online-Konfiguration konnte nicht geladen werden.';
  }
}

if (onDesktop && inline) {
  void configureInline();
} else if (onDesktop) {
  get('back').hidden = false;
  get('back').addEventListener('click', event => {
    if (!window.chrome?.webview) return;
    event.preventDefault();
    window.chrome.webview.postMessage('home');
  });
  get('create').hidden = false;
  get('status').textContent = 'Dateien werden vor dem Upload verschlüsselt.';
} else {
  const fields = Object.fromEntries(new URLSearchParams(location.hash.slice(1)));
  history.replaceState(null, '', location.pathname + location.search);
  start({ ...fields, expiresAt: Number(fields.expiresAt) }, 'phone')
    .catch(error => { get('status').textContent = error.message || 'Einladung konnte nicht geöffnet werden.'; });
}

