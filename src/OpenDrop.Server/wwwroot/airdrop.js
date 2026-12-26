(() => {
  const el = id => document.getElementById(id);
  const headers = { 'X-OpenDrop-UI': 'nearby' };
  const toggle = el('airdrop-toggle');
  const refresh = el('airdrop-refresh');
  const autoChannel = el('airdrop-auto-channel');
  const live = el('airdrop-live-status');
  const list = el('airdrop-peers');
  const discoveryHint = createDiscoveryHint(el('airdrop-hint'));
  let state, changing = false, uploading = false, snapshot, legacyLoaded = false;
  let localError = '', inspecting = false;

  const post = (path, body) => fetch('/owner/airdrop/' + path, {
    method: 'POST', headers: body == null ? headers : { ...headers, 'Content-Type': 'application/json' },
    ...(body == null ? {} : { body: JSON.stringify(body) })
  });

  function render(data) {
    state = data;
    toggle.textContent = data.enabled ? 'Deaktivieren' : 'Aktivieren';
    toggle.setAttribute('aria-pressed', String(data.enabled));
    toggle.disabled = changing || !data.available || data.stopping;
    refresh.disabled = changing || !data.ready || data.scanning || data.sending || uploading;
    live.textContent = data.channelSwitchSuggested && data.status.includes('AirDrop can only share channel')
      ? 'Der aktuelle WLAN-Kanal ist für AirDrop nicht geeignet. Der automatische Wechsel konnte nicht abgeschlossen werden.'
      : data.status;
    autoChannel.hidden = !data.channelSwitchSuggested || data.enabled || data.stopping || !data.available;
    autoChannel.disabled = changing;
    el('airdrop-help').hidden = autoChannel.hidden;
    toggle.title = data.enabled ? 'AirDrop ausschalten' : 'AirDrop einschalten · Bei Bedarf wird der WLAN-Kanal gewechselt; die Verbindung kann kurz unterbrochen werden.';
    el('airdrop-scan-status').textContent = localError || data.scanStatus ||
      (data.ready && !data.peers.length ? 'Suche nach AirDrop-Geräten …' : '');
    const busy = data.scanning || data.sending || uploading || inspecting || !data.ready;
    const peers = data.ready ? data.peers : [];
    discoveryHint.update(data.available && data.enabled && data.ready, peers.length);
    const key = JSON.stringify([peers, busy, data.legacyAvailable]);
    if (key !== snapshot) {
      snapshot = key;
      list.replaceChildren(...peers.map(peer => {
        const row = document.createElement('li');
        const info = document.createElement('div');
        const title = document.createElement('strong');
        title.textContent = peer.name;
        const subtitle = document.createElement('small');
        subtitle.textContent = peer.confirmed ? 'AirDrop-Empfänger' : 'AWDL-Gerät · Empfang noch nicht bestätigt';
        info.append(title, subtitle);
        const button = document.createElement('button');
        button.type = 'button';
        button.textContent = 'Senden';
        button.disabled = busy;
        button.setAttribute('aria-label', 'Datei an ' + peer.name + ' senden');
        button.onclick = () => selectFile(peer);
        const actions = document.createElement('div');
        actions.className = 'actions';
        actions.append(button);
        if (data.legacyAvailable && /^[0-9a-f]{2}(:[0-9a-f]{2}){5}$/i.test(peer.id)) {
          const inspect = document.createElement('button');
          inspect.type = 'button';
          inspect.textContent = 'Zertifikat erkennen';
          inspect.disabled = busy;
          inspect.onclick = () => inspectCertificate(peer);
          actions.append(inspect);
        }
        row.append(info, actions);
        return row;
      }));
    }
    const progress = el('airdrop-progress');
    const sendMessage = uploading ? 'Datei wird vorbereitet …' : data.sendStatus;
    el('airdrop-transfer').hidden = !sendMessage;
    el('airdrop-send-state').textContent = sendMessage;
    progress.hidden = !data.sending || !data.totalBytes;
    if (data.totalBytes > 0) progress.value = Math.min(100, data.sentBytes * 100 / data.totalBytes);
    el('settings-airdrop-card').hidden = !data.legacyAvailable;
    for (const control of el('airdrop-legacy-form').elements) control.disabled = data.enabled || data.stopping;
    if (data.legacyAvailable && !legacyLoaded) {
      legacyLoaded = true;
      fetch('/owner/airdrop/legacy').then(r => {
        if (!r.ok) throw new Error();
        return r.json();
      }).then(value => {
        el('airdrop-legacy-enabled').checked = value.enabled;
        el('airdrop-legacy-pin').value = value.pin;
      }).catch(() => { legacyLoaded = false; });
    }
  }

  el('airdrop-go-diagnosis').onclick = () => {
    document.querySelector('[aria-controls="diagnostics-view"]').click();
    el('check-airdrop').click();
  };

  toggle.onclick = async () => {
    if (changing || !state) return;
    changing = true; localError = '';
    toggle.disabled = true;
    try {
      const response = await post('enabled', { enabled: !state.enabled });
      const data = await response.json();
      render(data);
    } catch { localError = 'AirDrop konnte nicht geschaltet werden.'; }
    finally { changing = false; await load(); }
  };
  autoChannel.onclick = async () => {
    if (changing || !state || state.enabled) return;
    changing = true; localError = '';
    autoChannel.disabled = toggle.disabled = true;
    try {
      const response = await post('enabled', { enabled: true, autoChannel: true });
      render(await response.json());
    } catch { localError = 'WLAN-Wechsel konnte nicht gestartet werden.'; }
    finally { changing = false; await load(); }
  };
  refresh.onclick = async () => {
    discoveryHint.restart();
    localError = ''; refresh.disabled = true;
    try { if (!(await post('refresh')).ok) throw new Error(); }
    catch { localError = 'Suche konnte nicht gestartet werden.'; }
    finally { await load(); }
  };

  function selectFile(peer) {
    if (uploading || inspecting || state?.sending || !state?.ready) return;
    const input = document.createElement('input');
    input.type = 'file';
    input.onchange = async () => {
      const file = input.files?.[0];
      if (!file || uploading) return;
      if (file.size > 100 * 1024 * 1024) {
        localError = 'Maximal 100 MiB pro Datei.'; render(state); return;
      }
      uploading = true; localError = ''; render(state);
      try {
        const query = new URLSearchParams({ peer: peer.id, name: file.name });
        const response = await fetch('/owner/airdrop/send?' + query, {
          method: 'POST', headers: { ...headers, 'Content-Type': 'application/octet-stream' }, body: file
        });
        if (!response.ok) throw new Error();
      } catch { localError = 'Die Datei konnte nicht zum Senden vorbereitet werden.'; }
      finally { uploading = false; await load(); }
    };
    input.click();
  }

  function applyCandidate(candidate) {
    if (!/^[0-9a-f]{64}$/i.test(candidate.pin)) throw new Error();
    legacyLoaded = true;
    el('airdrop-legacy-pin').value = candidate.pin;
    el('airdrop-legacy-enabled').checked = true;
    el('airdrop-cert-candidate').textContent = candidate.matchesLocalCertificate
      ? 'Stimmt mit deinem lokal gespeicherten iPhone-Zertifikat überein. Prüfe, ob es dein Gerät ist, und speichere.'
      : 'Das Gerät meldet dieses Zertifikat. Vergleiche den Fingerabdruck unabhängig mit deinem eigenen Gerät, bevor du es speicherst.';
    el('airdrop-legacy-status').textContent = state?.enabled
      ? 'Schalte AirDrop aus, bevor du die Einstellung speicherst.' : '';
    document.querySelector('[aria-controls="settings-view"]').click();
  }
  async function inspectCertificate(peer) {
    if (inspecting || !state?.ready || state.scanning || state.sending) return;
    inspecting = true; localError = 'Zertifikat wird vom Gerät abgefragt …'; render(state);
    try {
      const response = await post('certificate/inspect?' + new URLSearchParams({peer: peer.id}));
      if (!response.ok) throw new Error();
      applyCandidate(await response.json());
      localError = '';
    } catch { localError = 'Kein älteres Zertifikat erkannt. Entsperre dein Gerät, öffne AirDrop und versuche es erneut.'; }
    finally { inspecting = false; await load(); }
  }
  el('airdrop-import-cert').onclick = async () => {
    const status = el('airdrop-cert-candidate');
    try {
      const response = await post('certificate/local');
      if (!response.ok) throw new Error();
      applyCandidate(await response.json());
    } catch { status.textContent = 'Keine gültige lokale Datei ~/iphone5-cert.pem gefunden. Nutze die Zertifikaterkennung beim Gerät.'; }
  };

  el('airdrop-legacy-form').onsubmit = async event => {
    event.preventDefault();
    const pin = el('airdrop-legacy-pin').value.replace(/:/g, '').trim();
    const status = el('airdrop-legacy-status');
    if (pin && !/^[0-9a-f]{64}$/i.test(pin)) {
      status.textContent = 'Bitte einen gültigen SHA-256-Fingerabdruck eingeben.'; return;
    }
    try {
      const response = await post('legacy', { enabled: el('airdrop-legacy-enabled').checked, pin });
      if (!response.ok) throw new Error();
      el('airdrop-legacy-pin').value = pin;
      status.textContent = 'Gespeichert. Gilt beim nächsten Start von AirDrop.';
      el('airdrop-cert-candidate').textContent = '';
    } catch { status.textContent = 'Speichern fehlgeschlagen. Schalte AirDrop zuerst aus.'; }
  };

  let loading = false, unavailable = false;
  async function load() {
    if (loading || unavailable) return;
    loading = true;
    try {
      const response = await fetch('/owner/airdrop/live', { cache: 'no-store', signal: AbortSignal.timeout(2500) });
      if (response.status === 404) {
        live.textContent = 'AirDrop ist auf Windows noch nicht verfügbar. Die Diagnose bleibt nutzbar.';
        discoveryHint.update(false, 0);
        el('airdrop-help').hidden = true;
        unavailable = true;
        return;
      }
      if (!response.ok) throw new Error();
      render(await response.json());
    } catch {
      live.textContent = 'AirDrop-Status nicht erreichbar.';
    } finally { loading = false; }
  }
  async function poll() {
    await load();
    if (!unavailable) setTimeout(poll, state?.enabled ? 500 : 1500);
  }
  poll();
})();
