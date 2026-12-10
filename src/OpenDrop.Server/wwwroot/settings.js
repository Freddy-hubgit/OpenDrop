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
    document.querySelector('#settings-version').textContent = 'Version ' + data.version;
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
