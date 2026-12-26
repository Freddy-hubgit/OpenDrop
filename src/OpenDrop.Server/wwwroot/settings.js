const desktop = window.chrome?.webview;
if (desktop) {
  const updateCheck = document.querySelector('#settings-update-check');
  const updateInstall = document.querySelector('#settings-update-install');
  const folder = document.querySelector('#settings-folder');
  const browserHttps = document.querySelector('#settings-browser-https');
  const browserCertificates = document.querySelector('#settings-browser-certificates');
  const taskbar = document.querySelector('#settings-taskbar');

  document.querySelector('#settings-navigation').hidden = false;
  for (const control of [updateCheck, updateInstall, folder, taskbar, browserHttps, browserCertificates]) {
    control.addEventListener('click', () => desktop.postMessage(control.id));
  }
  desktop.addEventListener('message', ({ data }) => {
    if (typeof data.notice === 'string') {
      document.querySelector('#desktop-notice').textContent = data.notice;
      return;
    }
    if (typeof data.version !== 'string') return;
    document.querySelector('#settings-version').textContent = 'Version ' + data.version + ' · ' + (window.openDropPlatformLabel ?? 'Windows');
    document.querySelector('#settings-folder-path').textContent = data.receiveFolder ?? '';
    document.querySelector('#settings-folder-note').textContent = data.canChooseFolder
      ? 'Ein neuer Ordner gilt nach einem Neustart von OpenDrop.'
      : 'Der Ordner wird über die Startkonfiguration vorgegeben.';
    document.querySelector('#settings-update-status').textContent = data.updateMessage;
    updateCheck.disabled = data.checking || data.installing;
    updateInstall.hidden = !data.canInstall;
    updateInstall.disabled = data.installing || data.checking;
    folder.disabled = !data.canChooseFolder || data.installing;
    taskbar.disabled = !data.hasTaskbarStarter;
    browserHttps.disabled = !data.browserTlsAvailable;
    browserCertificates.disabled = !data.browserTlsEnabled;
    browserHttps.textContent = data.browserTlsEnabled ? 'Lokales HTTPS ausschalten' : 'Lokales HTTPS einrichten';
    document.querySelector('#settings-browser-status').textContent = data.browserTlsError ??
      (!data.browserTlsAvailable ? 'Die HTTPS-Konfiguration wird über den Start vorgegeben.' :
        data.browserTlsEnabled !== data.browserTls ? 'Beende OpenDrop vollständig und starte es erneut. Verbinde den Laptop mit dem WLAN.' :
        data.browserTls ? 'Lokales HTTPS ist aktiv.' : 'Lokales HTTPS ist ausgeschaltet.');
  });
  desktop.postMessage('settings-init');
}

// Both platforms use the same local owner page. Only the native Windows
// desktop activates the WebView2 bridge; Linux uses the limited owner API.
(async function platformSettings() {
  const el = (id) => document.getElementById(id);
  const headers = { 'X-OpenDrop-UI': 'nearby' };
  try {
    const response = await fetch('/owner/settings/platform', { cache: 'no-store' });
    if (!response.ok) return;
    const data = await response.json();
    const label = [data.platform, data.architecture].filter(Boolean).join(' ');
    el('platform-label').textContent = label;
    document.title = 'OpenDrop – ' + label;
    el('settings-update-target').textContent = data.assetName ?? 'Kein Updatepaket für diese Plattform';
    if (desktop) {
      // The desktop bridge may refresh the version at any time, so preserve
      // its numeric version and add the platform there as well.
      window.openDropPlatformLabel = label;
      el('settings-version').textContent = 'Version ' + data.version + ' · ' + label;
      return;
    }
    if (data.platform !== 'Linux') return;

    el('settings-navigation').hidden = false;
    el('settings-browser-card').hidden = false;
    void configureLinuxBrowserHttps();
    el('settings-taskbar-card').hidden = true;

    async function configureLinuxBrowserHttps() {
      const button = el('settings-browser-https');
      const copy = el('settings-browser-certificates');
      const note = el('settings-browser-status');
      const path = el('settings-browser-path');
      let state;
      function draw(value) {
        state = value;
        button.disabled = !value.available;
        button.textContent = value.enabled ? 'Lokales HTTPS ausschalten' : 'Lokales HTTPS einrichten';
        copy.disabled = !value.enabled || !value.certificateFolder;
        copy.textContent = 'Zertifikatordner kopieren';
        path.hidden = !value.enabled || !value.certificateFolder;
        path.textContent = value.certificateFolder ?? '';
        note.textContent = !value.available ? 'HTTPS wird über die Startkonfiguration vorgegeben.' :
          value.enabled !== value.active ? (value.error ?? 'Beende OpenDrop vollständig und starte es erneut. Verbinde den Laptop mit dem WLAN.') :
          value.active ? 'Lokales HTTPS ist aktiv. Aktiviere OpenDrop in der Übersicht, um die Offline-Einladung anzuzeigen.' :
            'Lokales HTTPS ist ausgeschaltet.';
      }
      try {
        const response = await fetch('/owner/settings/browser-https', {cache: 'no-store'});
        if (!response.ok) throw new Error();
        draw(await response.json());
      } catch {
        note.textContent = 'HTTPS-Konfiguration nicht verfügbar.';
        return;
      }
      button.addEventListener('click', async () => {
        if (!window.confirm(state.enabled ? 'Lokales HTTPS ausschalten? Die Änderung gilt nach einem Neustart von OpenDrop.' :
          'Ein lokales Zertifikat für deinen PC erstellen? Installiere danach nur dessen öffentliches Stammzertifikat auf deinem eigenen Handy und starte OpenDrop neu.')) return;
        button.disabled = true;
        try {
          const response = await fetch('/owner/settings/browser-https', {
            method:'POST', headers:{...headers,'Content-Type':'application/json'},
            body:JSON.stringify({enabled:!state.enabled})
          });
          if (!response.ok) throw new Error();
          draw(await response.json());
          note.textContent = 'Gespeichert. Beende OpenDrop vollständig und starte es erneut.';
        } catch { note.textContent = 'HTTPS-Konfiguration konnte nicht gespeichert werden.'; }
        finally { button.disabled = !state.available; }
      });
      copy.addEventListener('click', async () => {
        try {
          await navigator.clipboard.writeText(state.certificateFolder);
          el('settings-browser-copy-status').textContent = 'Ordnerpfad kopiert.';
        } catch { el('settings-browser-copy-status').textContent = 'Kopieren nicht möglich. Verwende den oben angezeigten Pfad.'; }
      });
    }
    el('settings-version').textContent = 'Version ' + data.version + ' · ' + label;
    el('settings-folder-path').textContent = data.receiveFolder;
    const note = el('settings-folder-note');
    const form = el('settings-linux-folder');
    const input = el('settings-linux-folder-input');
    const choose = el('settings-folder');
    choose.hidden = true;
    form.hidden = !data.canChooseFolder;
    input.value = data.preferredFolder ?? data.receiveFolder;
    note.textContent = !data.canChooseFolder
      ? 'Der Ordner wird über die Startkonfiguration vorgegeben.'
      : data.preferredFolder && data.preferredFolder !== data.receiveFolder
        ? 'Gespeichert: ' + data.preferredFolder + ' – wirksam nach Neustart.'
        : 'Ein neuer Ordner gilt nach einem Neustart von OpenDrop.';
    form.addEventListener('submit', async (event) => {
      event.preventDefault();
      const button = form.querySelector('button');
      button.disabled = true;
      try {
        const response = await fetch('/owner/settings/folder', {
          method: 'POST', headers: { ...headers, 'Content-Type': 'application/json' },
          body: JSON.stringify({ folder: input.value })
        });
        if (!response.ok) {
          note.textContent = 'Ordner konnte nicht gespeichert werden. Prüfe den absoluten Pfad und die Zugriffsrechte.';
          return;
        }
        const saved = await response.json();
        input.value = saved.folder;
        note.textContent = 'Gespeichert: ' + saved.folder + ' – wirksam nach Neustart.';
      } catch {
        note.textContent = 'Der lokale OpenDrop-Server ist nicht erreichbar.';
      } finally { button.disabled = false; }
    });
    const check = el('settings-update-check');
    const install = el('settings-update-install');
    const status = el('settings-update-status');
    el('settings-linux-release').hidden = false;

    function renderUpdate(state) {
      status.textContent = state.message ?? 'Update-Status nicht verfügbar.';
      check.disabled = !data.assetName || !!state.checking || !!state.installing;
      install.hidden = !state.canInstall;
      install.disabled = !!state.installing || !!state.checking;
      install.textContent = 'Installieren und neu starten';
    }
    async function readUpdate() {
      const response = await fetch('/owner/settings/update', { cache: 'no-store' });
      if (!response.ok) throw new Error('Update status failed');
      return response.json();
    }
    try { renderUpdate(await readUpdate()); }
    catch {
      status.textContent = 'Linux-Updateprüfung verfügbar. Installation wird vom Server nicht unterstützt.';
      check.disabled = !data.assetName;
    }
    check.addEventListener('click', async () => {
      check.disabled = true;
      install.hidden = true;
      status.textContent = 'Prüfe Linux-Updates und lade das passende Paket herunter …';
      try {
        const response = await fetch('/owner/settings/update', { method: 'POST', headers });
        if (!response.ok) throw new Error('Update check failed');
        renderUpdate(await response.json());
      } catch {
        status.textContent = 'Updateprüfung fehlgeschlagen.';
        check.disabled = false;
      }
    });
    install.addEventListener('click', async () => {
      if (!window.confirm('Beende zuerst alle laufenden Übertragungen. OpenDrop wird für die Installation kurz geschlossen und über die App-Verknüpfung neu gestartet. Fortfahren?')) return;
      check.disabled = true;
      install.disabled = true;
      status.textContent = 'Entpacke und prüfe das Update …';
      try {
        const response = await fetch('/owner/settings/update/install', { method: 'POST', headers });
        const state = await response.json();
        if (!response.ok) {
          try { renderUpdate(await readUpdate()); } catch { check.disabled = false; install.disabled = false; }
          status.textContent = state.message ?? 'Installation konnte nicht vorbereitet werden.';
          return;
        }
        renderUpdate(state);
        status.textContent = 'Update geprüft. Warte auf den Neustart. Falls kein neues Fenster erscheint, öffne OpenDrop nach kurzer Wartezeit über das App-Symbol.';
        // Browser shells that stay open recover automatically; native launchers
        // may close when the server exits and will be opened by the helper.
        const oldVersion = data.version;
        for (let attempt = 0; attempt < 60; attempt++) {
          await new Promise(resolve => setTimeout(resolve, 2000));
          try {
            const response = await fetch('/owner/settings/platform', { cache: 'no-store' });
            if (!response.ok) continue;
            const next = await response.json();
            if (next.version !== oldVersion) { window.location.reload(); return; }
          } catch { /* Server is temporarily offline. */ }
        }
        status.textContent = 'Öffne OpenDrop erneut über das App-Symbol, um den Installationsstatus zu sehen.';
      } catch {
        try { renderUpdate(await readUpdate()); } catch {
          status.textContent = 'Der Server ist nicht erreichbar. Warte kurz und öffne OpenDrop über das App-Symbol.';
        }
      }
    });
  } catch {
    // Older servers continue to use their existing desktop settings.
  }
})();
