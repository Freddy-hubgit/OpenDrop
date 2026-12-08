const status = document.querySelector('#status');
const invite = document.querySelector('#invite');
const qr = document.querySelector('#qr');
const receipts = document.querySelector('#receipts');
let lastReceipts = '';
let refreshTimer;
let refreshSequence = 0;
const renewInvite = document.querySelector('#renew-invite');
const renewStatus = document.querySelector('#renew-status');

async function refresh() {
  clearTimeout(refreshTimer);
  const sequence = ++refreshSequence;
  try {
    const response = await fetch('/owner/invitation');
    if (!response.ok) throw new Error();
    const data = await response.json();
    if (sequence !== refreshSequence) return;
    const expired = Date.parse(data.expiresAt) <= Date.now();
    invite.href = data.invitation;
    invite.hidden = qr.hidden = expired;
    const copy = document.querySelector('#copy-invite');
    copy.hidden = expired || !data.windowsInvitation;
    copy.dataset.invitation = data.windowsInvitation ?? '';
    copy.textContent = data.appOnlyTls ? 'Windows-Einladung kopieren' : 'Einladungslink kopieren';
    const qrUrl = '/owner/qr.png?v=' + encodeURIComponent(data.generation);
    if (!expired && qr.getAttribute('src') !== qrUrl) qr.src = qrUrl;
    if (window.chrome?.webview) {
      invite.removeAttribute('target');
      invite.textContent = 'Einladung hier öffnen';
    }

    const expiry = new Date(data.expiresAt).toLocaleTimeString();
    const localOnly = new URL(data.invitation).hostname === '127.0.0.1';
    status.textContent = expired
      ? 'Einladung abgelaufen. Erneuere den QR-Code für eine neue Einladung.'
      : localOnly
        ? (data.appOnlyTls
            ? 'Für Windows-Übertragungen die WLAN-Sichtbarkeit einschalten und die Windows-Einladung kopieren. Gültig bis ' + expiry + '.'
            : 'Nur auf diesem PC erreichbar. Einladung gültig bis ' + expiry + '.')
        : 'Im gleichen WLAN scannen. Einladung gültig bis ' + expiry + '.';

    document.querySelector('#folder').textContent = data.inbox;
    document.querySelector('#history-save-warning').hidden = !data.historySaveFailed;
    const snapshot = JSON.stringify(data.receipts);
    if (snapshot !== lastReceipts) {
      document.querySelector('#empty').hidden = data.receipts.length > 0;
      receipts.replaceChildren(...data.receipts.slice().reverse().map(receipt => {
        const item = document.createElement('li');
        item.className = 'card transfer-card';
        const title = document.createElement('h2');
        title.textContent = receipt.name;
        const details = document.createElement('p');
        details.textContent = new Date(receipt.receivedAt).toLocaleString('de-DE') + ' · ' +
          (receipt.sender || 'Absender unbekannt') + ' · ' + receipt.bytes.toLocaleString('de-DE') + ' Byte';
        item.append(title, details);
        if (window.chrome?.webview) {
          const explorer = document.createElement('button');
          explorer.type = 'button';
          explorer.textContent = 'Im Explorer anzeigen';
          explorer.onclick = () => window.chrome.webview.postMessage('receipt:' + receipt.id);
          item.append(explorer);
        }
        return item;
      }));
      lastReceipts = snapshot;
    }
  } catch {
    if (sequence !== refreshSequence) return;
    invite.hidden = qr.hidden = true;
    document.querySelector('#copy-invite').hidden = true;
    status.textContent = 'Der Empfangsserver ist momentan nicht erreichbar.';
  } finally {
    if (sequence === refreshSequence) refreshTimer = window.setTimeout(refresh, 2500);
  }
}

renewInvite.addEventListener('click', async () => {
  renewInvite.disabled = true;
  renewStatus.textContent = '';
  try {
    const response = await fetch('/owner/invitation/renew', {
      method: 'POST',
      headers: { 'X-OpenDrop-UI': 'nearby' }
    });
    if (!response.ok) throw new Error();
    await refresh();
    renewStatus.textContent = 'Neue Einladung erstellt.';
  } catch {
    renewStatus.textContent = 'Der QR-Code konnte nicht erneuert werden.';
  } finally {
    renewInvite.disabled = false;
  }
});

refresh();

const checkAirDrop = document.querySelector('#check-airdrop');
const airDropStatus = document.querySelector('#airdrop-status');
const airDropAdapters = document.querySelector('#airdrop-adapters');

checkAirDrop.addEventListener('click', async () => {
  checkAirDrop.disabled = true;
  airDropStatus.textContent = 'WLAN-Adapter werden gesucht …';
  airDropAdapters.replaceChildren();
  try {
    const response = await fetch('/owner/airdrop', { signal: AbortSignal.timeout(5000) });
    if (!response.ok) throw new Error();
    const result = await response.json();
    const interfaceDetails = result.interfaces.map(adapter => {
      const mode = adapter.operationMode === 4 ? 'Managed' : adapter.operationMode === 2147483648 ? 'Monitor' :
        adapter.operationMode ?? ('Windows-Fehler ' + adapter.operationModeError);
      return adapter.description + ' · Modus: ' + mode + ' · Kanal: ' +
        (adapter.channel ?? ('Windows-Fehler ' + adapter.channelError));
    });
    const npcapDetails = result.npcap.adapters.map(adapter => {
      const description = result.interfaces.find(item => item.id === adapter.id)?.description ?? adapter.id;
      const code = adapter.monitorQuery;
      const monitor = code === 1 ? 'möglich' : code === 0 ? 'nicht verfügbar' :
        (adapter.error || ('Fehler ' + code));
      const format = adapter.linkType || adapter.linkTypeError || 'unbekannt';
      return description + ' · Npcap-Monitor-Modus: ' + monitor + ' · Aktuelles Mitschnittformat: ' + format;
    });
    const details = [...interfaceDetails, ...result.capabilities, result.npcap.version, result.npcap.error,
      ...npcapDetails, ...result.notes].filter(Boolean);
    airDropStatus.textContent = result.message;
    airDropAdapters.replaceChildren(...details.map(adapter => {
      const item = document.createElement('li');
      item.textContent = adapter;
      return item;
    }));
  } catch {
    airDropStatus.textContent = 'Der AirDrop-Status konnte nicht geladen werden.';
  } finally {
    checkAirDrop.disabled = false;
  }
});
