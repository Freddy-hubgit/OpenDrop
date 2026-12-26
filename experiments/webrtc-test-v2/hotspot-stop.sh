#!/usr/bin/env bash
set -Eeuo pipefail
umask 077
STATE="$HOME/.local/state/opendrop-webrtc-test-v2"
if [[ ! -f "$STATE/session" ]]; then echo 'Kein V2-Test aktiv.'; exit 0; fi
mapfile -t data < "$STATE/session"
[[ ${#data[@]} -eq 5 ]] || { echo 'Ungültige Sitzungsdatei.'; exit 1; }
PID=${data[0]}; START=${data[1]}; UUID=${data[2]}; OLD=${data[3]}; IFACE=${data[4]}
[[ "$PID" =~ ^[0-9]+$ && "$START" =~ ^[0-9]+$ && "$UUID" =~ ^[0-9a-f-]{36}$ ]] || exit 1
if [[ -r "/proc/$PID/stat" ]] && [[ $(awk '{print $22}' "/proc/$PID/stat") == "$START" ]] && tr '\0' '\n' < "/proc/$PID/cmdline" | grep -Eq '(^|/)hotspot-start\.sh$'; then
  kill -TERM "$PID"
  echo 'Beenden und WLAN wiederherstellen …'
  for i in {1..40}; do [[ -f "$STATE/session" ]] || { echo 'Test beendet.'; exit 0; }; sleep 1; done
  echo 'Startskript meldet keinen Abschluss. Bitte Ausgabe des ersten Terminals prüfen.'; exit 1
fi
exec 9>"$STATE/lock"; flock -n 9 || { echo 'Sitzung ist noch aktiv.'; exit 1; }
# Wiederherstellung nach unerwartetem Abbruch, ausschließlich das bekannte Testprofil.
if nmcli -g connection.uuid connection show uuid "$UUID" >/dev/null 2>&1; then
  NAME=$(nmcli -g connection.id connection show uuid "$UUID")
  [[ "$NAME" == OpenDrop-Test-* ]] || { echo 'Profil nicht als Testprofil erkannt. Nichts geändert.'; exit 1; }
  nmcli connection down uuid "$UUID" || true
  nmcli connection delete uuid "$UUID"
fi
if [[ -n "$OLD" && "$OLD" != '--' ]]; then nmcli --wait 25 connection up uuid "$OLD" ifname "$IFACE" || echo 'Bitte ursprüngliches WLAN manuell verbinden.'; fi
rm -f "$STATE/session"
echo 'Test beendet.'
