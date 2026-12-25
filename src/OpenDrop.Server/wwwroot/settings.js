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
    el('settings-browser-card').hidden = true;
    el('settings-taskbar-card').hidden = true;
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
    const status = el('settings-update-status');
    el('settings-linux-release').hidden = false;
    status.textContent = 'Linux-Pakete werden separat geprüft. Automatische Installation ist noch nicht verfügbar.';
    check.disabled = !data.assetName;
    check.addEventListener('click', async () => {
      check.disabled = true;
      status.textContent = 'Prüfe Linux-Updates …';
      try {
        const response = await fetch('/owner/settings/update', { method: 'POST', headers });
        if (!response.ok) throw new Error('Update check failed');
        status.textContent = (await response.json()).message;
      } catch {
        status.textContent = 'Updateprüfung fehlgeschlagen.';
      } finally { check.disabled = false; }
    });
  } catch {
    // Older servers continue to use their existing desktop settings.
  }
})();
