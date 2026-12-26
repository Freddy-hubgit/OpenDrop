#!/usr/bin/env bash
# Smoke test of the actual published Linux server. No phone or Wi-Fi required.
set -euo pipefail
app="$(cd "$1" && pwd)/OpenDrop.Server"
version="$2"
tmp="$(mktemp -d)"
pid=""
cleanup() {
  if [[ -n "$pid" ]]; then kill "$pid" 2>/dev/null || true; wait "$pid" 2>/dev/null || true; fi
  rm -rf -- "$tmp"
}
trap cleanup EXIT
mkdir -p "$tmp/config" "$tmp/home"
HOME="$tmp/home" XDG_CONFIG_HOME="$tmp/config" "$app" --OpenDrop:Port=5198 --OpenDrop:FriendDirectory="$tmp/config" >"$tmp/server.log" 2>&1 &
pid=$!
url=http://127.0.0.1:5198
for i in {1..60}; do
  if curl -fsS "$url/owner/settings/platform" >"$tmp/platform.json" 2>/dev/null; then break; fi
  if ! kill -0 "$pid" 2>/dev/null; then cat "$tmp/server.log"; exit 1; fi
  sleep 1
done
python - "$tmp/platform.json" "$version" <<'PY'
import json, sys
d = json.load(open(sys.argv[1]))
assert d["platform"] == "Linux"
assert d["architecture"] == "x64"
assert d["version"] == sys.argv[2]
assert d["assetName"] == "OpenDrop-Linux-linux-x64.tar.gz"
assert d["canChooseFolder"]
PY
curl -fsS "$url/owner" >"$tmp/owner.html"
grep -q 'settings-linux-folder' "$tmp/owner.html"
curl -fsS "$url/owner/quick-share" | python -c 'import json,sys; d=json.load(sys.stdin); assert d["browserSend"] and not d["enabled"]'
curl -fsS "$url/owner/nearby" | python -c 'import json,sys; assert not json.load(sys.stdin)["visible"]'
curl -fsS -H 'X-OpenDrop-UI: nearby' -H 'Content-Type: application/json' --data '{"enabled":true}' "$url/owner/quick-share/enabled" | python -c 'import json,sys; assert json.load(sys.stdin)["enabled"]'
[[ -f "$tmp/config/quick-share.enabled" ]]
# Regressions for the async owner endpoints: a bare RequestDelegate silently
# discards Task<IResult>, leaving an empty response and incorrect HTTP status.
for endpoint in start stop; do
  [[ "$(curl -s -o /dev/null -w '%{http_code}' -X POST "$url/owner/offline/$endpoint")" == 404 ]]
done
curl -fsS "$url/owner/offline/status" | python -c 'import json,sys; d=json.load(sys.stdin); assert d["supported"] and not d["active"]'
# Quick Share is already enabled: start must reject before touching NetworkManager.
[[ "$(curl -s -o "$tmp/offline-conflict.json" -w '%{http_code}' -X POST -H 'X-OpenDrop-UI: nearby' "$url/owner/offline/start")" == 409 ]]
python -c 'import json,sys; assert "Deaktiviere zuerst" in json.load(open(sys.argv[1]))' "$tmp/offline-conflict.json"
curl -fsS -X POST -H 'X-OpenDrop-UI: nearby' "$url/owner/offline/stop" | python -c 'import json,sys; d=json.load(sys.stdin); assert not d["active"] and not d["ready"]'
echo 'Offline hotspot action response and authorization: OK'

# Even without a physical Wi-Fi card, the separate backend must attempt to start.
for i in {1..20}; do
  curl -fsS "$url/owner/quick-share" >"$tmp/quick-share.json"
  if python -c 'import json,sys; d=json.load(open(sys.argv[1])); assert d["enabled"] and d["status"] != "Aus"' "$tmp/quick-share.json" 2>/dev/null; then break; fi
  sleep .5
done
python -c 'import json,sys; d=json.load(open(sys.argv[1])); assert d["enabled"] and d["status"] != "Aus", d' "$tmp/quick-share.json"
curl -fsS "$url/owner/nearby" | python -c 'import json,sys; assert not json.load(sys.stdin)["visible"]'
curl -fsS -H 'X-OpenDrop-UI: nearby' -H 'Content-Type: application/json' --data '{"enabled":false}' "$url/owner/quick-share/enabled" | python -c 'import json,sys; assert not json.load(sys.stdin)["enabled"]'
[[ ! -e "$tmp/config/quick-share.enabled" ]]
echo 'Independent Quick Share activation and OpenDrop visibility: OK'
payload=$(python -c 'import json,sys; print(json.dumps({"folder":sys.argv[1]}))' "$tmp/received")
[[ "$(curl -s -o /dev/null -w '%{http_code}' -H 'Content-Type: application/json' --data "$payload" "$url/owner/settings/folder")" == 404 ]]
curl -fsS -H 'X-OpenDrop-UI: nearby' -H 'Content-Type: application/json' --data "$payload" "$url/owner/settings/folder"
[[ "$(cat "$tmp/config/receive-folder.txt")" == "$tmp/received" ]]
[[ -d "$tmp/received" ]]
echo 'Linux settings and Quick Share API smoke test: OK'
# Local HTTPS setup is opt-in. The root private key must never be readable by other users.
curl -fsS "$url/owner/settings/browser-https" | python -c 'import json,sys; d=json.load(sys.stdin); assert d["available"] and not d["enabled"] and not d["active"]'
[[ "$(curl -s -o /dev/null -w '%{http_code}' -H 'Content-Type: application/json' --data '{"enabled":true}' "$url/owner/settings/browser-https")" == 404 ]]
curl -fsS -H 'X-OpenDrop-UI: nearby' -H 'Content-Type: application/json' --data '{"enabled":true}' "$url/owner/settings/browser-https" | python -c 'import json,sys; d=json.load(sys.stdin); assert d["enabled"] and not d["active"]'
[[ "$(stat -c '%a' "$tmp/config/Browser-HTTPS-private/root-key.pem")" == 600 ]]
[[ "$(stat -c '%a' "$tmp/config/Browser-HTTPS-private")" == 700 ]]
openssl x509 -in "$tmp/config/Browser-HTTPS/OpenDrop-Stammzertifikat.cer" -inform DER -noout
[[ -s "$tmp/config/Browser-HTTPS/OpenDrop-iPhone.mobileconfig" ]]
curl -fsS -H 'X-OpenDrop-UI: nearby' -H 'Content-Type: application/json' --data '{"enabled":false}' "$url/owner/settings/browser-https" | python -c 'import json,sys; assert not json.load(sys.stdin)["enabled"]'
echo 'Linux local HTTPS setup and private key permissions: OK'



# The installation UI is enabled only in the managed per-user directory.
# Exercise the packaged server there, with an isolated home, without contacting GitHub.
kill "$pid"
wait "$pid" || true
pid=""
managed="$tmp/home/.local/share/opendrop/dev-server"
mkdir -p "$managed"
cp -a "$(dirname "$app")/." "$managed/"
[[ -f "$managed/update-linux.py" ]]
[[ -f "$managed/linux-desktop.py" ]]
python -m py_compile "$managed/linux-desktop.py"
HOME="$tmp/home" XDG_CONFIG_HOME="$tmp/config" "$managed/OpenDrop.Server" --OpenDrop:Port=5198 --OpenDrop:FriendDirectory="$tmp/config" >"$tmp/managed-server.log" 2>&1 &
pid=$!
for i in {1..60}; do
  if curl -fsS "$url/owner/settings/update" >"$tmp/update.json" 2>/dev/null; then break; fi
  if ! kill -0 "$pid" 2>/dev/null; then cat "$tmp/managed-server.log"; exit 1; fi
  sleep 1
done
python - "$tmp/update.json" <<'PYUPDATE'
import json, sys
d = json.load(open(sys.argv[1]))
assert d["managed"], d
assert not d["canInstall"] and not d["installing"], d
PYUPDATE
[[ "$(curl -s -o /dev/null -w '%{http_code}' -X POST "$url/owner/settings/update/install")" == 404 ]]
[[ "$(curl -s -o /dev/null -w '%{http_code}' -X POST -H 'X-OpenDrop-UI: nearby' "$url/owner/settings/update/install")" == 409 ]]
echo 'Managed Linux update UI, authorization and package guard: OK'


# Online transfer is embedded in the receive view; the old local QR is absent.
python - "$tmp/owner.html" <<'PYHTML'
import sys
from pathlib import Path
html = Path(sys.argv[1]).read_text()
receive = html.split('<section id="receive-view"', 1)[1].split('<section id="friends-view"', 1)[0]
assert 'id="online-transfer-panel"' in receive
assert 'id="online-qr"' in receive
assert 'id="local-qr"' in receive
assert 'id="overview-channel"' in receive
assert 'id="nearby-devices"' in receive
assert 'id="quick-share-peers"' in receive
assert 'id="airdrop-peers"' in receive
assert 'id="qr"' not in receive
assert 'href="/online.html"' not in html
PYHTML
curl -fsS "$url/owner/device-status" | python -c 'import json,sys; d=json.load(sys.stdin); assert d["name"] and "ssid" in d and "channel" in d'
curl -fsS "$url/owner/online/config" | python -c 'import json,sys; d=json.load(sys.stdin); assert d["configured"] and d["automatic"] and d["url"] == "https://ngdvrtmkcxtapjpqpuoh.supabase.co/functions/v1/opendrop-relay"'
config=$(python -c 'import json; print(json.dumps({"url":"https://example.invalid/functions/v1/opendrop-relay","adminKey":"a"*64}))')
[[ "$(curl -s -o /dev/null -w '%{http_code}' -H 'Content-Type: application/json' --data "$config" "$url/owner/online/config")" == 404 ]]
curl -fsS -H 'X-OpenDrop-UI: nearby' -H 'Content-Type: application/json' --data "$config" "$url/owner/online/config" | python -c 'import json,sys; d=json.load(sys.stdin); assert d["configured"] and "adminKey" not in d'
[[ "$(stat -c '%a' "$tmp/home/.local/share/opendrop/online-relay.json")" == 600 ]]
curl -fsS -D "$tmp/headers" "$url/owner" > /dev/null
grep -qi 'connect-src.*https://example.invalid' "$tmp/headers"
save_url="$url/owner/online/save?sessionId=12345678901234567890123456789012&name=test-online.txt"
[[ "$(curl -s -o /dev/null -w '%{http_code}' -H 'Content-Type: application/octet-stream' --data-binary 'test' "$save_url")" == 404 ]]
for i in 1 2; do
  curl -fsS -H 'X-OpenDrop-UI: nearby' -H 'Content-Type: application/octet-stream' --data-binary 'test' "$save_url" > "$tmp/save-$i.json"
done
python - "$tmp/save-1.json" "$tmp/save-2.json" "$tmp/received" <<'PYSAVE'
import json,sys,pathlib
a,b=[json.load(open(p)) for p in sys.argv[1:3]]
assert a["id"]==b["id"]
assert a["method"]=="Online"
assert (pathlib.Path(sys.argv[3])/a["storedName"]).read_bytes()==b"test"
PYSAVE
echo 'Online configuration, owner authorization and receive save: OK'


