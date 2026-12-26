const status = document.querySelector('#status');
const invite = document.querySelector('#invite');
const receipts = document.querySelector('#receipts');
let lastReceipts = '';
let refreshTimer;
let refreshSequence = 0;
const renewInvite = document.querySelector('#renew-invite');
const renewStatus = document.querySelector('#renew-status');
const localQrDisclosure = createQrDisclosure(document.querySelector('#local-qr-tile'), document.querySelector('#local-qr-toggle'));
const localHttpsSetup = document.querySelector('#local-https-setup');
localHttpsSetup.addEventListener('click', () => {
  document.querySelector('[aria-controls="settings-view"]').click();
  document.querySelector('#settings-browser-card').scrollIntoView({block: 'center'});
});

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
    const canOpen = !expired && (!data.browserTls || data.visible);
    invite.hidden = !canOpen;
    const copy = document.querySelector('#copy-invite');
    copy.hidden = expired || !data.windowsInvitation;
    copy.dataset.invitation = data.windowsInvitation ?? '';
    copy.textContent = data.appOnlyTls || data.browserTls ? 'Windows-Einladung kopieren' : 'Einladungslink kopieren';
    if (window.chrome?.webview) {
      invite.removeAttribute('target');
      invite.textContent = 'Einladung hier öffnen';
    }

    const expiry = new Date(data.expiresAt).toLocaleTimeString();
    const localOnly = new URL(data.invitation).hostname === '127.0.0.1';
    localHttpsSetup.hidden = !localOnly;
    status.textContent = expired
      ? 'Einladung abgelaufen. Erneuere die Einladung für eine neue Einladung.'
      : localOnly
        ? (data.appOnlyTls
            ? 'Für Windows-Übertragungen die WLAN-Sichtbarkeit einschalten und die Windows-Einladung kopieren. Gültig bis ' + expiry + '.'
            : 'Nur auf diesem PC erreichbar. Richte lokales HTTPS für einen WLAN-QR-Code ein.')
        : data.browserTls && !data.visible
          ? 'Aktiviere OpenDrop in der Übersicht, bevor du den Link mit dem Handy öffnest.'
          : 'Im gleichen WLAN öffnen. Einladung gültig bis ' + expiry + '.';

    const qr = document.querySelector('#local-qr');
    const qrAvailable = !expired && !localOnly && canOpen;
    localQrDisclosure.setAvailable(qrAvailable);
    if (qrAvailable && qr.dataset.generation !== String(data.generation)) {
      qr.dataset.generation = String(data.generation);
      qr.src = '/owner/qr.png?v=' + encodeURIComponent(data.generation);
    }
    if (!qrAvailable) { qr.removeAttribute('src'); delete qr.dataset.generation; }
    document.querySelector('#overview-status').textContent = 'Empfangsserver bereit';
    const folderPath = document.querySelector('#folder');
    folderPath.textContent = data.inbox;
    folderPath.title = data.inbox;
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
        const direction = receipt.isOutgoing ? 'Gesendet' : 'Empfangen';
        const peer = receipt.isOutgoing ? receipt.recipient : receipt.sender;
        const party = peer
          ? (receipt.isOutgoing ? 'An ' : 'Von ') + peer
          : (receipt.isOutgoing ? 'Empfänger unbekannt' : 'Absender unbekannt');
        const method = ({
          Browser: 'Browser-Upload', Lan: 'OpenDrop im WLAN', QuickShare: 'Quick Share', AirDrop: 'AirDrop', Online: 'Online-Transfer'
        })[receipt.method] ?? 'Übertragungsart nicht erfasst';
        details.textContent = [direction, method, new Date(receipt.receivedAt).toLocaleString('de-DE'),
          party, receipt.bytes.toLocaleString('de-DE') + ' Byte'].join(' · ');
        item.append(title, details);
        if (!receipt.isOutgoing && receipt.storedName && window.chrome?.webview) {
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
    invite.hidden = true;
    document.querySelector('#copy-invite').hidden = true;
    status.textContent = 'Der Empfangsserver ist momentan nicht erreichbar.';
    document.querySelector('#overview-status').textContent = 'Empfangsserver nicht erreichbar';
    localQrDisclosure.setAvailable(false);
    localHttpsSetup.hidden = true;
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
    renewStatus.textContent = 'Die Einladung konnte nicht erneuert werden.';
  } finally {
    renewInvite.disabled = false;
  }
});

refresh();

const checkAirDrop = document.querySelector('#check-airdrop');
const airDropStatus = document.querySelector('#airdrop-status');
const airDropResults = document.querySelector('#airdrop-results');
const airDropReadiness = document.querySelector('#airdrop-readiness');
const airDropAdapters = document.querySelector('#airdrop-adapters');
const airDropCapabilities = document.querySelector('#airdrop-capabilities');
const airDropDriverDetails = document.querySelector('#airdrop-driver-details');
const airDropNpcap = document.querySelector('#airdrop-npcap');

const airDropMarkers = {
  ok: { icon: '✓', label: 'Bestätigt' },
  warning: { icon: '!', label: 'Unklar oder eingeschränkt' },
  blocked: { icon: '✕', label: 'Fehlt oder nicht unterstützt' }
};

function airDropRow(text, state) {
  const item = document.createElement('li');
  if (state) {
    const marker = document.createElement('span');
    marker.className = 'diagnosis-marker ' + state;
    marker.setAttribute('role', 'img');
    marker.setAttribute('aria-label', airDropMarkers[state].label);
    marker.textContent = airDropMarkers[state].icon;
    item.append(marker);
  }
  const description = document.createElement('span');
  description.textContent = text;
  item.append(description);
  return item;
}

function capabilityState(line) {
  const value = line.slice(line.indexOf(':') + 1).trim();
  if (/^(nicht unterstützt|not supported|unsupported|nein|no)[.!]?$/i.test(value)) return 'blocked';
  if (/^(unterstützt|supported|ja|yes)[.!]?$/i.test(value)) return 'ok';
  return undefined;
}

checkAirDrop.addEventListener('click', async () => {
  checkAirDrop.disabled = true;
  airDropStatus.textContent = 'WLAN-Adapter werden gesucht …';
  airDropResults.hidden = true;
  try {
    const response = await fetch('/owner/airdrop', { signal: AbortSignal.timeout(12000) });
    if (!response.ok) throw new Error();
    const result = await response.json();
    if (result.platform === 'Linux') {
      document.querySelector('#airdrop-npcap-heading').textContent = 'AWDL und Owly';
      airDropReadiness.replaceChildren(
        airDropRow(result.installed ? 'Owly ist installiert.' : 'Owly fehlt.', result.installed ? 'ok' : 'blocked'),
        airDropRow(result.state === 'ready' ? 'WLAN-Karte laut Owly einsatzbereit.' : 'Funkzugang nicht bestätigt.', result.state === 'ready' ? 'ok' : 'warning'),
        airDropRow('Empfangen und Senden stehen in der Übersicht zur Verfügung.', result.installed ? 'ok' : 'warning'));
      airDropAdapters.replaceChildren(...(result.adapters.length
        ? result.adapters.map(adapter => airDropRow(adapter, 'ok'))
        : [airDropRow('Kein WLAN-Adapter über sysfs gefunden.', 'warning')]));
      airDropCapabilities.replaceChildren(...result.capabilities.map(line => airDropRow(line)));
      airDropDriverDetails.hidden = !result.capabilities.length;
      airDropNpcap.replaceChildren(
        airDropRow(result.awdlActive ? 'AWDL-Schnittstelle awdl0 aktiv.' : 'AWDL derzeit ausgeschaltet.', result.awdlActive ? 'ok' : 'warning'),
        airDropRow(result.legacyAvailable ? 'Verbindungsmöglichkeit für ältere Geräte.' : 'Standard-Owly-Client.', result.installed ? 'ok' : 'warning'),
        ...result.notes.map(line => airDropRow(line, 'warning')));
      airDropStatus.textContent = result.message;
      airDropResults.hidden = false;
      return;
    }
    document.querySelector('#airdrop-npcap-heading').textContent = 'Npcap und Mitschnitt';
    const readiness = [airDropRow('OpenDrop hat noch keinen AWDL-Empfang implementiert.', 'blocked')];
    if (result.state === 'monitor-unavailable')
      readiness.push(airDropRow('Der WLAN-Adapter meldet keinen Monitor-Modus.', 'blocked'));

    const adapters = [];
    if (result.interfaces.length === 0)
      adapters.push(airDropRow('Windows hat keinen WLAN-Adapter für die Diagnose gemeldet.', 'warning'));

    for (const adapter of result.interfaces) {
      adapters.push(airDropRow('WLAN-Adapter erkannt: ' + adapter.description, 'ok'));
      const mode = adapter.operationMode === 4 ? 'Managed' : adapter.operationMode === 2147483648 ? 'Monitor' :
        adapter.operationMode ?? ('Windows-Fehler ' + adapter.operationModeError);
      const channel = adapter.channel ?? ('Windows-Fehler ' + adapter.channelError);
      const state = adapter.operationMode == null || adapter.channel == null ? 'warning' : 'ok';
      adapters.push(airDropRow('Aktueller WLAN-Modus: ' + mode + ' · Kanal: ' + channel, state));
    }

    for (const note of result.notes)
      adapters.push(airDropRow(note, 'warning'));

    const capture = [];
    if (result.npcap.version)
      capture.push(airDropRow('Npcap geladen: ' + result.npcap.version, 'ok'));
    if (result.npcap.error)
      capture.push(airDropRow(result.npcap.error, result.npcap.version ? 'warning' : 'blocked'));

    if (!result.npcap.error && result.npcap.adapters.length === 0)
      capture.push(airDropRow('Npcap hat keinen passenden WLAN-Adapter für den Mitschnitt gemeldet.', 'warning'));

    for (const adapter of result.npcap.adapters) {
      const description = result.interfaces.find(item => item.id === adapter.id)?.description ?? adapter.id;
      const code = adapter.monitorQuery;
      const monitor = code === 1 ? 'möglich' : code === 0 ? 'nicht verfügbar' :
        (adapter.error || ('Fehler ' + (code ?? 'unbekannt')));
      capture.push(airDropRow(description + ' · Npcap-Monitor-Modus: ' + monitor,
        code === 1 ? 'ok' : code === 0 ? 'blocked' : 'warning'));
      const format = adapter.linkType || adapter.linkTypeError || 'unbekannt';
      const rawWifi = /^802\.11/.test(format);
      capture.push(airDropRow('Aktuelles Mitschnittformat: ' + format +
        (rawWifi ? '' : ' · Rohe 802.11-Frames sind in diesem Modus nicht nachgewiesen.'),
        rawWifi ? 'ok' : 'warning'));
    }

    airDropReadiness.replaceChildren(...readiness);
    airDropAdapters.replaceChildren(...adapters);
    airDropCapabilities.replaceChildren(...result.capabilities.map(line => airDropRow(line, capabilityState(line))));
    airDropDriverDetails.hidden = result.capabilities.length === 0;
    airDropNpcap.replaceChildren(...capture);
    airDropStatus.textContent = result.message;
    airDropResults.hidden = false;
  } catch {
    airDropStatus.textContent = 'Der AirDrop-Status konnte nicht geladen werden.';
  } finally {
    checkAirDrop.disabled = false;
  }
});

