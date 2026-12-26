#!/usr/bin/env bash
set -Eeuo pipefail
umask 077
cd -- "$(dirname -- "${BASH_SOURCE[0]}")"
DIR=$PWD
IFACE=${ODROP_IFACE:-wlp1s0}
QT_PY=${ODROP_QT_PY:-$HOME/owly-desktop/.venv/bin/python}
PY="$DIR/.venv/bin/python"
STATE="$HOME/.local/state/opendrop-webrtc-test-v2"
mkdir -p "$STATE"; chmod 700 "$STATE"
exec 9>"$STATE/lock"
flock -n 9 || { echo 'Ein Test läuft schon.'; exit 1; }
[[ ! -e "$STATE/session" ]] || { echo 'Alte Test-Sitzung gefunden. Erst hotspot-stop.sh ausführen.'; exit 1; }
[[ -x "$PY" && -x "$QT_PY" ]] || { echo 'Test- oder PySide6-Umgebung fehlt.'; exit 1; }
"$PY" -c 'import qrcode, PIL' || { echo 'qrcode[pil] fehlt.'; exit 1; }
"$QT_PY" -c 'from PySide6.QtWebEngineWidgets import QWebEngineView' || exit 1
if ss -ltnH 'sport = :5181' | grep -q .; then echo 'Port 5181 ist bereits belegt. Alten Testserver zuerst beenden.'; exit 1; fi
OLD=$(nmcli -g GENERAL.CON-UUID device show "$IFACE")
[[ "$OLD" == '--' ]] && OLD=''
if [[ -n "$OLD" ]]; then
  old_name=$(nmcli -g connection.id connection show uuid "$OLD")
  if [[ "$old_name" == OpenDrop-Test-* ]]; then echo 'Ein älterer Test-Hotspot ist aktiv. Beende ihn zuerst und verbinde das normale WLAN.'; exit 1; fi
fi
UUID=$(/bin/cat /proc/sys/kernel/random/uuid)
SSID="OpenDrop-Test-$($PY -c 'import secrets; print(secrets.token_hex(2))')"
PASS=$($PY -c 'import secrets; print(secrets.token_hex(8))')
PID_START=$(awk '{print $22}' "/proc/$$/stat")
printf '%s\n' "$$" "$PID_START" "$UUID" "$OLD" "$IFACE" > "$STATE/session"
server_pid=''; gui_pid=''
cleanup(){
  trap - EXIT INT TERM
  set +e
  for pid in "$gui_pid" "$server_pid"; do if [[ -n "$pid" ]]; then kill "$pid" 2>/dev/null; wait "$pid" 2>/dev/null; fi; done
  if nmcli -g connection.uuid connection show uuid "$UUID" >/dev/null 2>&1; then
    nmcli connection down uuid "$UUID" >/dev/null 2>&1
    nmcli connection delete uuid "$UUID" >/dev/null 2>&1 || { echo 'Hotspot konnte nicht gelöscht werden. Stoppskript erneut ausführen.'; return 1; }
  fi
  if [[ -n "$OLD" ]]; then nmcli --wait 25 connection up uuid "$OLD" ifname "$IFACE" || echo 'Bitte ursprüngliches WLAN manuell verbinden.'; fi
  rm -f "$STATE/session"
  echo 'Test beendet.'
}
trap cleanup EXIT
trap 'exit 130' INT
trap 'exit 143' TERM
nmcli connection add type wifi ifname "$IFACE" con-name "$SSID" ssid "$SSID" connection.uuid "$UUID" connection.autoconnect no 802-11-wireless.mode ap 802-11-wireless.band bg 802-11-wireless-security.key-mgmt wpa-psk 802-11-wireless-security.psk "$PASS" ipv4.method shared ipv6.method disabled >/dev/null
nmcli --wait 25 connection up uuid "$UUID" ifname "$IFACE"
IP=$(nmcli -g IP4.ADDRESS device show "$IFACE" | sed -n '1{s@/.*@@;p;}')
[[ -n "$IP" ]] || { echo 'Hotspot hat keine IPv4-Adresse.'; exit 1; }
printf '\nWLAN: %s\nPasswort: %s\nHotspot-IP: %s\n' "$SSID" "$PASS" "$IP"
"$PY" - "$SSID" "$PASS" <<'PY'
import sys,qrcode
q=qrcode.QRCode(border=4);q.add_data(f'WIFI:T:WPA;S:{sys.argv[1]};P:{sys.argv[2]};;');q.print_ascii(invert=True)
PY
printf '\nWLAN-QR scannen oder Zugangsdaten eingeben. Mobile Daten deaktivieren.\nDann im Testfenster Test starten.\n'
"$PY" "$DIR/local.py" "$IP" 9>&- & server_pid=$!
for i in {1..50}; do
  if "$PY" -c 'import urllib.request; urllib.request.urlopen("http://127.0.0.1:5181/", timeout=0.3).close()' 2>/dev/null; then break; fi
  kill -0 "$server_pid" 2>/dev/null || { echo 'Server konnte nicht starten.'; exit 1; }
  sleep .1
done
"$QT_PY" "$DIR/desktop.py" 9>&- & gui_pid=$!
wait "$gui_pid"
