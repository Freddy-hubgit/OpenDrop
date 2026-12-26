(() => {
  const el = id => document.getElementById(id);
  const headers = { 'X-OpenDrop-UI': 'nearby' };
  const toggle = el('airdrop-toggle');
  const refresh = el('airdrop-refresh');
  const autoChannel = el('airdrop-auto-channel');
  const live = el('airdrop-live-status');
  const list = el('airdrop-peers');
  let state, changing = false, uploading = false, snapshot, legacyLoaded = false;
  let localError = '';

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
    el('airdrop-help').hidden = data.available && data.enabled;
    live.textContent = data.channelSwitchSuggested && data.status.includes('AirDrop can only share channel')
      ? 'Der aktuelle WLAN-Kanal ist für AirDrop nicht geeignet. OpenDrop kann einen passenden Zugangspunkt suchen.'
      : data.status;
    autoChannel.hidden = !data.channelSwitchSuggested || data.enabled || data.stopping || !data.available;
    autoChannel.disabled = changing;
    el('airdrop-channel-hint').hidden = autoChannel.hidden;
    toggle.title = data.enabled ? 'AirDrop ausschalten' : 'AirDrop einschalten';
    el('airdrop-scan-status').textContent = localError || data.scanStatus ||
      (data.ready ? 'Öffne AirDrop auf dem entsperrten Apple-Gerät und aktualisiere die Liste.' : '');
    const busy = data.scanning || data.sending || uploading || !data.ready;
    const peers = data.ready ? data.peers : [];
    const key = JSON.stringify([peers, busy]);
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
        row.append(info, button);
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
    localError = ''; refresh.disabled = true;
    try { if (!(await post('refresh')).ok) throw new Error(); }
    catch { localError = 'Suche konnte nicht gestartet werden.'; }
    finally { await load(); }
  };

  function selectFile(peer) {
    if (uploading || state?.sending || !state?.ready) return;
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
        el('airdrop-help').hidden = false;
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
