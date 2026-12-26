const visible = document.querySelector('#visible');
const friendsVisible = document.querySelector('#friends-visible');
const quickMode = document.querySelector('#quick-mode');
const quickTile = document.querySelector('#quick-tile');
const explorerSend = document.querySelector('#explorer-send');
const desktopSend = window.chrome?.webview;
desktopSend?.addEventListener('message', ({ data }) => {
  if (data?.type !== 'explorer-send-file') return;
  document.querySelector('#explorer-send-file').textContent = data.name ? 'Zum Senden ausgewählt: ' + data.name : '';
  explorerSend.hidden = !data.name;
  if (data.name && data.navigate) document.querySelector('[aria-controls="receive-view"]').click();
});
document.querySelector('#explorer-send-clear').onclick = () => desktopSend?.postMessage('explorer-send-clear');

const quickModeStatus = document.querySelector('#quick-mode-status');
const savedFriends = document.querySelector('#saved-friends');
const friendsStatus = document.querySelector('#friends-status');
let previousFriends;
const discoveryStatus = document.querySelector('#discovery-status');
const devices = document.querySelector('#nearby-devices');
const connect = document.querySelector('#connect-peer');
const inviteInput = document.querySelector('#peer-invite');
const connectStatus = document.querySelector('#connect-status');
let selected;
let updating = false;
let previous = '';
let generation = 0;

async function loadQuickMode() {
  try {
    const response = await fetch('/owner/quick-visibility');
    if (!response.ok) throw new Error();
    const settings = await response.json();
    quickMode.value = settings.mode;
    quickTile.checked = settings.tileEnabled;
    quickTile.disabled = false;
    quickMode.disabled = false;
  } catch {
    quickModeStatus.textContent = 'Der Win+A-Modus konnte nicht geladen werden.';
  }
}

quickMode.addEventListener('change', async () => {
  quickMode.disabled = true;
  quickModeStatus.textContent = '';
  try {
    const response = await fetch('/owner/quick-visibility', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json', 'X-OpenDrop-UI': 'nearby' },
      body: JSON.stringify({ mode: quickMode.value })
    });
    if (!response.ok) throw new Error();
    quickMode.disabled = false;
  } catch {
    await loadQuickMode();
    quickModeStatus.textContent = 'Der Win+A-Modus konnte nicht gespeichert werden.';
  }
});
quickTile.addEventListener('change', async () => {
  quickTile.disabled = true;
  quickModeStatus.textContent = '';
  try {
    const response = await fetch('/owner/quick-visibility/tile', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json', 'X-OpenDrop-UI': 'nearby' },
      body: JSON.stringify({ enabled: quickTile.checked })
    });
    if (!response.ok) throw new Error();
    quickTile.checked = (await response.json()).tileEnabled;
    quickTile.disabled = false;
  } catch {
    await loadQuickMode();
    quickModeStatus.textContent = 'Die Kachel-Einstellung konnte nicht gespeichert werden.';
  }
});
if (desktopSend) {
  document.querySelector("#windows-quick-menu").hidden = false;
  loadQuickMode();
}

function draw({ visible: active, friendsVisible: friendsActive, error, devices: peers, friends }) {
  friendsVisible.checked = friendsActive;
  friendsStatus.textContent = !friends.length ? 'Noch keine gespeicherten Freunde.'
    : friendsActive ? 'Deine Freunde können dich im WLAN finden.' : 'Freundes-Sichtbarkeit ist aus.';
  const friendSnapshot = JSON.stringify(friends);
  if (previousFriends !== friendSnapshot) {
    previousFriends = friendSnapshot;
    savedFriends.replaceChildren(...friends.map(friend => {
      const row = document.createElement('li');
      const name = document.createElement('span');
      const remove = document.createElement('button');
      name.textContent = friend.name;
      remove.textContent = 'Entfernen';
      remove.setAttribute('aria-label', friend.name + ' entfernen');
      remove.onclick = () => mutateNearby('/owner/friends/remove', { id: friend.id });
      row.append(name, remove);
      return row;
    }));
  }
  visible.setAttribute('aria-pressed', String(active));
  visible.textContent = active ? 'Deaktivieren' : 'Aktivieren';
  visible.disabled = updating;
  document.querySelector('#opendrop-refresh').disabled = !active && !friendsActive;
  discoveryStatus.textContent = !active && !friendsActive ? 'Ausgeschaltet · aktiviere OpenDrop für die Suche.'
    : error ?? (peers.length ? '' : 'Suche nach OpenDrop-Geräten im gleichen WLAN …');
  if (selected && !peers.some(peer => peer.address === selected.address && peer.origin === selected.origin)) {
    selected = null;
    connect.hidden = true;
  }
  const key = JSON.stringify(peers.map(({ name, address, origin, pin, isFriend }) => [name, address, origin, pin, isFriend]));
  if (previous === key) return;
  previous = key;
  devices.replaceChildren(...peers.map(peer => {
    const item = document.createElement('li');
    const name = document.createElement('strong');
    const detail = document.createElement('small');
    name.textContent = peer.name;
    detail.textContent = [peer.isFriend ? 'Freund' : '', peer.origin ? '' : 'HTTPS-Empfang aus']
      .filter(Boolean).join(' · ');
    item.append(name);
    if (detail.textContent) item.append(detail);
    if (peer.origin) {
      const choose = document.createElement('button');
      if (peer.pin && window.chrome?.webview) {
        choose.textContent = 'Verbinden';
        choose.onclick = () => askDevice(peer);
        item.append(choose);
        if (!peer.isFriend) {
          const add = document.createElement('button');
          add.textContent = 'Als Freund hinzufügen';
          add.onclick = () => askDevice(peer, true);
          item.append(add);
        }
        return item;
      }
      choose.textContent = 'Einladung eingeben';
      choose.onclick = () => {
        selected = peer;
        document.querySelector('#peer-name').textContent = peer.name;
        connect.hidden = false;
        inviteInput.value = '';
        connectStatus.textContent = '';
        inviteInput.focus();
      };
      item.append(choose);
    }
    return item;
  }));
}

let quickPeerSnapshot = '';

const quickShareView = document.querySelector('#receive-view');
const quickSharePanel = document.querySelector('#quick-share-send');
const quickShareHint = document.querySelector('#quick-share-hint');
let quickShareHintTimer;

function updateQuickShareHint() {
  clearTimeout(quickShareHintTimer);
  const show = !quickShareView.hidden && !quickSharePanel.hidden && !document.hidden;
  if (!show) {
    quickShareHint.hidden = true;
  } else if (quickShareHint.hidden) {
    quickShareHintTimer = setTimeout(() => { quickShareHint.hidden = false; }, 10000);
  }
}

const quickShareVisibility = new MutationObserver(updateQuickShareHint);
for (const element of [quickShareView, quickSharePanel])
  quickShareVisibility.observe(element, { attributeFilter: ['hidden'] });
document.addEventListener('visibilitychange', updateQuickShareHint);
updateQuickShareHint();

const quickRefresh = document.querySelector('#quick-share-refresh');
const quickRefreshState = document.querySelector('#quick-share-refresh-state');
let quickPeers = [];
let quickBaseline;
let refreshingQuickShare = false;
let quickShareReady = false;
let quickBrowserError = '';
let fastInitiation = 'unsupported';
let fastViewActive = false;
let fastRequestQueue = Promise.resolve();

function postQuickSearch(action) {
  // Serialize start and stop so a rapid view change cannot leave a late start.
  const next = fastRequestQueue.catch(() => {}).then(async () => {
    const response = await fetch('/owner/quick-share/' + action, {
      method: 'POST', keepalive: action === 'stop-search',
      headers: { 'X-OpenDrop-UI': 'nearby' }
    });
    if (!response.ok) throw new Error();
  });
  fastRequestQueue = next;
  return next;
}

function syncFastSearchView() {
  const active = fastInitiation !== 'unsupported' && quickShareReady &&
    !quickShareView.hidden && !quickSharePanel.hidden && !document.hidden;
  if (active === fastViewActive) return;
  fastViewActive = active;
  postQuickSearch(active ? 'refresh' : 'stop-search').catch(() => {
    // The existing WLAN list is still usable even if Bluetooth is unavailable.
  });
}
const fastSearchObserver = new MutationObserver(syncFastSearchView);
for (const element of [quickShareView, quickSharePanel])
  fastSearchObserver.observe(element, { attributeFilter: ['hidden'] });
document.addEventListener('visibilitychange', syncFastSearchView);
window.addEventListener('pagehide', () => {
  if (!fastViewActive) return;
  fastViewActive = false;
  postQuickSearch('stop-search').catch(() => {});
});


function updateQuickListStatus() {
  if (!quickShareReady || refreshingQuickShare) return;
  if (quickBrowserError) { quickRefreshState.textContent = quickBrowserError; return; }
  if (fastInitiation === 'starting' || fastInitiation === 'active') {
    quickRefreshState.textContent = 'Bluetooth- und WLAN-Suche aktiv (bis zu 45 Sekunden) …';
    return;
  }
  if (fastInitiation === 'unavailable' && !quickPeers.some(peer => peer.hasPublicName || peer.learnedName)) {
    quickRefreshState.textContent = 'Bluetooth-Suche nicht verfügbar. WLAN-Suche bleibt aktiv.';
    return;
  }
  if (quickPeers.some(peer => peer.hasPublicName || peer.learnedName)) {
    quickRefreshState.textContent = '';
  } else {
    quickRefreshState.textContent = quickPeers.length
      ? 'Kein Gerät mit öffentlichem Namen gefunden.'
      : 'Noch keine Geräte gefunden. Öffne am Handy „Empfangen“.';
  }
}

quickRefresh.addEventListener('click', async () => {
  quickBrowserError = '';
  refreshingQuickShare = true;
  quickRefresh.disabled = true;
  quickBaseline = new Map(quickPeers.map(peer => [peer.id, peer.name]));
  quickRefreshState.textContent = 'Suche nach Quick-Share-Geräten …';
  try {
    await postQuickSearch('refresh');
    await new Promise(resolve => setTimeout(resolve, 6500));
    const status = await fetch('/owner/quick-share');
    if (!status.ok) throw new Error();
    renderQuickShare(await status.json());
    refreshingQuickShare = false;
    updateQuickListStatus();
  } catch {
    quickRefreshState.textContent = 'Suche fehlgeschlagen. Prüfe, ob Quick Share aktiviert und eine WLAN-Verbindung verfügbar ist.';
  } finally {
    refreshingQuickShare = false;
    quickRefresh.disabled = !quickShareReady;
  }
});

const quickShareToggle = document.querySelector('#quick-share-toggle');
let quickShareChanging = false;
quickShareToggle.addEventListener('click', async () => {
  quickShareChanging = true;
  quickShareToggle.disabled = true;
  try {
    const response = await fetch('/owner/quick-share/enabled', {
      method: 'POST',
      headers: { 'X-OpenDrop-UI': 'nearby', 'Content-Type': 'application/json' },
      body: JSON.stringify({ enabled: quickShareToggle.getAttribute('aria-pressed') !== 'true' })
    });
    if (!response.ok) throw new Error();
    renderQuickShare(await response.json());
  } catch {
    document.querySelector('#quick-share-status').textContent = 'Quick Share konnte nicht umgeschaltet werden.';
  } finally {
    quickShareChanging = false;
    quickShareToggle.disabled = false;
  }
});

let quickBrowserUploading = false;

function selectQuickShareFile(peer) {
  if (quickBrowserUploading) return;
  const input = document.createElement('input');
  input.type = 'file';
  input.addEventListener('change', async () => {
    const file = input.files?.[0];
    if (!file || quickBrowserUploading) return;
    quickBrowserError = '';
    if (file.size > 100 * 1024 * 1024) {
      quickBrowserError = 'Maximal 100 MiB pro Datei.';
      quickRefreshState.textContent = quickBrowserError;
      return;
    }
    quickBrowserUploading = true;
    const indicator = document.querySelector('#quick-share-transfer');
    const status = document.querySelector('#quick-share-send-state');
    indicator.hidden = false;
    status.textContent = 'Datei wird zum Senden vorbereitet …';
    try {
      const query = new URLSearchParams({ peer, name: file.name });
      const response = await fetch('/owner/quick-share/send?' + query, {
        method: 'POST',
        headers: { 'X-OpenDrop-UI': 'nearby', 'Content-Type': 'application/octet-stream' },
        body: file
      });
      if (!response.ok) throw new Error();
      const state = await fetch('/owner/quick-share');
      if (state.ok) renderQuickShare(await state.json());
    } catch {
      quickBrowserError = 'Datei konnte nicht zum Senden vorbereitet werden.';
      quickRefreshState.textContent = quickBrowserError;
    } finally {
      quickBrowserUploading = false;
    }
  }, { once: true });
  input.click();
}

function renderQuickShare({ enabled, status, peers, sending, browserSend, fastInitiation: fastState }) {
  const quickShare = document.querySelector('#quick-share-status');
  quickShare.textContent = !enabled ? 'Ausgeschaltet · aktiviere Quick Share für die Suche und den Empfang.'
    : status === 'Aus' ? 'Quick Share startet …' : 'Quick Share · ' + status;
  const available = Boolean(window.chrome?.webview || browserSend);
  quickShareToggle.disabled = !available || quickShareChanging;
  quickShareToggle.textContent = enabled ? 'Deaktivieren' : 'Aktivieren';
  quickShareToggle.setAttribute('aria-pressed', String(enabled));
  quickShare.hidden = false;
  const hidden = !enabled || !available;
  if (quickSharePanel.hidden !== hidden) quickSharePanel.hidden = hidden;
  fastInitiation = browserSend && typeof fastState === 'string' ? fastState : 'unsupported';
  quickShareReady = !hidden && status === 'Im WLAN angekündigt';
  syncFastSearchView();
  if (hidden) { quickRefresh.disabled = true; return; }
  const busy = quickBrowserUploading || sending?.state === 'connecting' || sending?.state === 'pin';
  quickPeers = peers;
  quickRefresh.disabled = refreshingQuickShare || !quickShareReady;
  const isNew = peer => (peer.hasPublicName || peer.learnedName) && quickBaseline?.size > 0 &&
    quickBaseline.get(peer.id) !== peer.name;
  const ordered = [...peers].sort((a, b) => Number(isNew(b)) - Number(isNew(a)) ||
    a.name.localeCompare(b.name, 'de'));
  const snapshot = JSON.stringify([ordered.map(peer => [peer, isNew(peer)]), busy]);
  if (snapshot !== quickPeerSnapshot) {
    const makeRow = peer => {
      const row = document.createElement('li');
      const button = document.createElement('button');
      button.type = 'button';
      const info = document.createElement('div');
      const name = document.createElement('strong');
      name.textContent = peer.name;
      info.append(name);
      button.textContent = 'Senden';
      button.setAttribute('aria-label', 'Datei an ' + peer.name + ' senden');
      button.disabled = busy;
      button.onclick = () => {
        if (window.chrome?.webview) window.chrome.webview.postMessage('quick-share-send:' + peer.id);
        else if (browserSend) selectQuickShareFile(peer.id);
      };
      row.append(info, button);
      if (peer.learnedName) {
        const detail = document.createElement('small');
        detail.textContent = 'Name aus bestätigter Übertragung · nicht verifiziert';
        info.append(detail);
      }
      return row;
    };
    const named = ordered.filter(peer => peer.hasPublicName || peer.learnedName);
    const unnamed = ordered.filter(peer => !peer.hasPublicName && !peer.learnedName);
    document.querySelector('#quick-share-peers').replaceChildren(...named.map(makeRow));
    const details = document.querySelector('#quick-share-unnamed');
    details.hidden = unnamed.length === 0;
    details.querySelector('summary').textContent = 'Geräte ohne öffentlichen Namen (' + unnamed.length + ')';
    document.querySelector('#quick-share-unnamed-peers').replaceChildren(...unnamed.map(makeRow));
    quickPeerSnapshot = snapshot;
  }
  updateQuickListStatus();
  const transfer = document.querySelector('#quick-share-transfer');
  const pin = document.querySelector('#quick-share-send-pin');
  const statusLine = document.querySelector('#quick-share-send-state');
  const code = /^\d{4}$/.test(sending?.pin ?? '') ? sending.pin : '';
  const message = quickBrowserUploading && sending?.state !== 'connecting' && sending?.state !== 'pin'
    ? 'Datei wird zum Senden vorbereitet …' : ({
    connecting: 'Verbindung wird aufgebaut …',
    pin: 'Vergleiche die PIN auf beiden Geräten und bestätige am Zielgerät.',
    sent: 'Datei gesendet.',
    declined: 'Übertragung abgelehnt. Die Datei wurde nicht gesendet.',
    failed: 'Die Übertragung ist fehlgeschlagen.',
    unavailable: 'Gerät oder Datei nicht verfügbar. Maximal 100 MiB pro Datei.'
  })[sending?.state] ?? '';
  const changed = statusLine.textContent !== message || pin.querySelector('strong').textContent !== code;
  transfer.hidden = !message && !code;
  transfer.classList.toggle('transfer-error', ['declined', 'failed', 'unavailable'].includes(sending?.state));
  pin.hidden = !code;
  if (changed) {
    statusLine.textContent = message;
    pin.querySelector('strong').textContent = code;
    if (message && !quickShareView.hidden)
      transfer.scrollIntoView({ block: 'nearest' });
  }
}

async function fetchPeers(options) {
  try {
    const quickResponse = await fetch('/owner/quick-share', options);
    if (quickResponse.status === 404) document.querySelector('#quick-share-status').textContent = 'Auf diesem System nicht verfügbar.';
    if (quickResponse.ok) {
      const data = await quickResponse.json();
      if (!quickShareChanging) renderQuickShare(data);
    }
  } catch {
    // The local transfer controls remain usable if this status is unavailable.
  }
  return fetchOpenDropPeers(options);
}

async function fetchOpenDropPeers(options) {
  const response = await fetch('/owner/nearby', options);
  if (!response.ok) throw new Error();
  return response.json();
}

const openDropRefresh = document.querySelector('#opendrop-refresh');
openDropRefresh.addEventListener('click', async () => {
  openDropRefresh.disabled = true;
  const current = ++generation;
  try {
    const data = await fetchOpenDropPeers({ cache: 'no-store' });
    if (!updating && current === generation) draw(data);
  } catch {
    if (current === generation) discoveryStatus.textContent = 'Die OpenDrop-Liste konnte nicht aktualisiert werden.';
  } finally {
    openDropRefresh.disabled = visible.getAttribute('aria-pressed') !== 'true' && !friendsVisible.checked;
  }
});

async function pollNearby() {
  if (!updating) {
    try {
      const current = generation;
      const data = await fetchPeers();
      if (!updating && current === generation) draw(data);
    } catch {
      discoveryStatus.textContent = 'Die Gerätesuche ist momentan nicht erreichbar.';
    }
  }
  setTimeout(pollNearby, 2000);
}
async function mutateNearby(path, payload) {
  if (updating) return;
  generation++;
  updating = true;
  visible.disabled = friendsVisible.disabled = true;
  try {
    const response = await fetch(path, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json', 'X-OpenDrop-UI': 'nearby' },
      body: JSON.stringify(payload)
    });
    if (!response.ok) throw new Error();
    draw(await response.json());
  } catch {
    discoveryStatus.textContent = 'Die Änderung konnte nicht gespeichert werden.';
  } finally {
    updating = false;
    visible.disabled = friendsVisible.disabled = false;
  }
}
visible.addEventListener('click', () => mutateNearby('/owner/nearby', { enabled: visible.getAttribute('aria-pressed') !== 'true' }));
friendsVisible.addEventListener('change', () =>
  mutateNearby('/owner/friends/visible', { enabled: friendsVisible.checked }));
connect.addEventListener('submit', event => {
  event.preventDefault();
  let link;
  try { link = new URL(inviteInput.value.trim()); } catch { }
  if (!selected || !link || link.origin !== selected.origin || link.pathname !== '/' ||
      link.username || link.password || link.search || !/^#pair=[0-9A-F]{64}(?:&pin=[0-9A-F]{64})?$/.test(link.hash)) {
    connectStatus.textContent = 'Füge den vollständigen HTTPS-Einladungslink dieses Geräts ein.';
    return;
  }
  if (window.chrome?.webview) window.chrome.webview.postMessage(link.href);
  else window.open(link.href, '_blank', 'noopener,noreferrer');
});
document.querySelector('#copy-invite').addEventListener('click', async () => {
  const status = document.querySelector('#copy-status');
  try {
    await navigator.clipboard.writeText(document.querySelector('#copy-invite').dataset.invitation);
    status.textContent = 'Einladungslink kopiert.';
  } catch {
    status.textContent = 'Link konnte nicht kopiert werden.';
  }
});
pollNearby();

