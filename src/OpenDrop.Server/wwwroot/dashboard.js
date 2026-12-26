const navigationButtons = [...document.querySelectorAll('.navigation button[aria-controls]')];
const navigationViews = navigationButtons.map(button => document.getElementById(button.getAttribute('aria-controls')));

navigationButtons.forEach((button, selected) => {
  button.addEventListener('click', () => {
    navigationButtons.forEach((item, index) => {
      const active = selected === index;
      if (active) item.setAttribute('aria-current', 'page');
      else item.removeAttribute('aria-current');
      navigationViews[index].hidden = !active;
    });
    navigationViews[selected].querySelector('h1').focus();
  });
});

document.querySelector('#home-button').addEventListener('click', () => navigationButtons[0].click());


const onlineTab = document.querySelector('#direct-online');
const offlineTab = document.querySelector('#direct-offline');
function showDirect(online) {
  onlineTab.setAttribute('aria-pressed', String(online));
  offlineTab.setAttribute('aria-pressed', String(!online));
  document.querySelector('#online-transfer-panel').hidden = !online;
  document.querySelector('#local-transfer-panel').hidden = online;
}
onlineTab.onclick = () => showDirect(true);
offlineTab.onclick = () => showDirect(false);
async function updateOverview() {
  try {
    const response = await fetch('/owner/device-status', {cache: 'no-store', signal: AbortSignal.timeout(6000)});
    if (!response.ok) throw new Error();
    const data = await response.json();
    document.querySelector('#overview-device').textContent = data.name;
    document.querySelector('#overview-wifi').textContent = data.ssid || 'Nicht verfügbar';
    document.querySelector('#overview-channel').textContent = 'Kanal: ' + (data.channel ?? '—');
  } catch {
    document.querySelector('#overview-wifi').textContent = 'Nicht verfügbar';
    document.querySelector('#overview-channel').textContent = 'Kanal: —';
  } finally { setTimeout(updateOverview, 10000); }
}
void updateOverview();

// Presentation only: keep the current invitation and transfer session alive.
function createQrDisclosure(tile, button) {
  let available = false;
  let expanded = true;
  function render() {
    const shown = available && expanded;
    tile.hidden = !shown;
    button.hidden = !available;
    button.setAttribute('aria-expanded', String(shown));
    button.textContent = expanded ? 'QR-Code ausblenden' : 'QR-Code anzeigen';
  }
  button.addEventListener('click', () => {
    if (!available) return;
    expanded = !expanded;
    render();
  });
  render();
  return {
    setAvailable(value) {
      available = Boolean(value);
      render();
    }
  };
}
