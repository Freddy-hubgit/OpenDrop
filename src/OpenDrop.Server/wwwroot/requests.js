const requestDialog = document.querySelector('#incoming-request');
const requestText = document.querySelector('#incoming-text');
const transferStatus = document.querySelector('#request-status');
let incomingId;
let isQuickShare = false;
let isAirDrop = false;
const incomingTitle = document.querySelector('#incoming-title');
const friendOffer = document.querySelector('#friend-offer');
const friendOfferLabel = document.querySelector('#friend-offer-label');
let sendingRequest = false;
let asking = false;

async function connectionApi(path, payload) {
  const response = await fetch(path, payload === undefined ? undefined : {
    method: 'POST',
    headers: { 'Content-Type': 'application/json', 'X-OpenDrop-UI': 'nearby' },
    body: JSON.stringify(payload)
  });
  if (!response.ok) throw new Error();
  return response.json();
}

function explainResult(state) {
  return {
    declined: 'Die Anfrage wurde abgelehnt.',
    cooldown: 'Nach drei Ablehnungen sind weitere Anfragen fünf Minuten gesperrt.',
    busy: 'Eine Anfrage für dieses Gerät ist bereits offen oder der Empfänger ist beschäftigt.',
    expired: 'Die Anfrage ist abgelaufen.',
    unreachable: 'Das Gerät ist für Verbindungsanfragen nicht erreichbar.'
  }[state] ?? 'Die Anfrage ist fehlgeschlagen.';
}

async function askDevice(peer, addFriend = false) {
  if (sendingRequest) return;
  sendingRequest = true;
  transferStatus.textContent = 'Verbindungsanfrage wird gesendet …';
  const secret = Array.from(crypto.getRandomValues(new Uint8Array(32)),
    byte => byte.toString(16).padStart(2, '0')).join('').toUpperCase();
  try {
    const offer = await connectionApi('/owner/request', { address: peer.address, secret, addFriend });
    if (offer.state !== 'pending') {
      transferStatus.textContent = explainResult(offer.state);
      return;
    }
    transferStatus.textContent = 'Warte auf ' + peer.name + '. Vergleicht den Code ' + offer.code + '.';
    for (let i = 0; i < 32; i++) {
      await new Promise(resolve => setTimeout(resolve, 3000));
      const result = await connectionApi('/owner/request/status', { address: peer.address, id: offer.id, secret, addFriend });
      if (result.state === 'pending') continue;
      if (result.state === 'accepted' && result.invitation) {
        const link = new URL(result.invitation);
        if (link.origin !== peer.origin || !/^#pair=[0-9A-F]{64}&pin=[0-9A-F]{64}$/.test(link.hash))
          throw new Error();
        transferStatus.textContent = 'Anfrage angenommen.';
        window.chrome.webview.postMessage(link.href);
        return;
      }
      transferStatus.textContent = explainResult(result.state);
      return;
    }
    transferStatus.textContent = explainResult('expired');
  } catch {
    transferStatus.textContent = explainResult('unreachable');
  } finally {
    sendingRequest = false;
  }
}

async function pollIncoming() {
  if (!asking) {
    try {
      const quick = await fetch('/owner/quick-share/request').then(response =>
        response.ok ? response.json() : null).catch(() => null);
      const air = await fetch('/owner/airdrop/live').then(response =>
        response.ok ? response.json() : null).catch(() => null);
      const requests = quick?.request || air?.request ? [] : await connectionApi('/owner/requests');
      const request = air?.request ?? quick?.request ?? requests.find(item => item.id === incomingId) ?? requests[0];
      if (asking) { setTimeout(pollIncoming, 1000); return; }
      isAirDrop = Boolean(air?.request);
      isQuickShare = !isAirDrop && Boolean(quick?.request);
      incomingTitle.textContent = isAirDrop ? 'AirDrop-Anfrage' : isQuickShare ? 'Quick-Share-Anfrage' : 'Verbindungsanfrage';
      if (!request) {
        if (requestDialog.open) requestDialog.close();
        incomingId = undefined;
      } else {
        if (incomingId !== request.id) friendOffer.checked = false;
        friendOfferLabel.hidden = isAirDrop || isQuickShare || !request.addFriend;
        incomingId = request.id;
        requestText.textContent = isAirDrop
          ? request.sender + ' möchte senden: ' + request.files.join(', ') +
            '. Nur annehmen, wenn du den Absender erwartest. Anfrage läuft in ' +
            Math.max(0, Math.ceil((Date.parse(request.expiresAt) - Date.now()) / 1000)) + ' s ab.'
          : isQuickShare
          ? request.sender + ' möchte „' + request.name + '“ (' + request.size.toLocaleString('de-DE') +
            ' Byte) senden. Bestätige nur, wenn beide Geräte den PIN ' + request.pin + ' anzeigen.'
          : request.name + ' möchte sich verbinden. Vergleicht den Code ' +
            request.code + ' persönlich oder telefonisch, bevor du annimmst.' +
            (request.addFriend ? ' Das Gerät möchte außerdem als Freund gespeichert werden.' : '');
        if (!requestDialog.open) {
          requestDialog.showModal();
          if (isAirDrop || isQuickShare) document.querySelector('#request-decline').focus();
        }
      }
    } catch { }
  }
  setTimeout(pollIncoming, 1000);
}

async function respond(accept) {
  if (!incomingId || asking) return;
  asking = true;
  try {
    if (isAirDrop) {
      const response = await fetch('/owner/airdrop/request', {
        method: 'POST', headers: { 'Content-Type': 'application/json', 'X-OpenDrop-UI': 'nearby' },
        body: JSON.stringify({ id: incomingId, accept })
      });
      transferStatus.textContent = !response.ok ? 'Die AirDrop-Anfrage ist abgelaufen.'
        : accept ? 'AirDrop-Übertragung angenommen.' : 'AirDrop-Anfrage abgelehnt.';
      incomingId = undefined;
      requestDialog.close();
      return;
    }
    if (isQuickShare) {
      const result = await connectionApi('/owner/quick-share/request', { id: incomingId, accept });
      transferStatus.textContent = !result.applied ? 'Die Quick-Share-Anfrage ist abgelaufen.'
        : accept ? 'Quick-Share-Übertragung angenommen.' : 'Quick-Share-Anfrage abgelehnt.';
      incomingId = undefined;
      requestDialog.close();
      return;
    }
    const result = await connectionApi('/owner/requests/respond', { id: incomingId, accept, addFriend: accept && !friendOfferLabel.hidden && friendOffer.checked });
    if (result.state === 'friend-save-failed') {
      requestText.textContent = 'Die Freundesliste konnte nicht gespeichert werden. Du kannst ohne Freundschaft annehmen.';
      return;
    }
    transferStatus.textContent = result.state === 'accepted' ? 'Verbindung angenommen.'
      : result.state === 'declined' ? 'Verbindung abgelehnt.' : explainResult(result.state);
    incomingId = undefined;
    requestDialog.close();
  } catch {
    transferStatus.textContent = 'Die Entscheidung konnte nicht gespeichert werden.';
  } finally {
    asking = false;
  }
}
document.querySelector('#request-accept').onclick = () => respond(true);
document.querySelector('#request-decline').onclick = () => respond(false);
requestDialog.addEventListener('cancel', event => { event.preventDefault(); respond(false); });
pollIncoming();
