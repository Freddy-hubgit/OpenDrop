"""Exercise the actual Linux server with a fake Owly CLI, never real radios."""
import json
import hashlib
import ssl
import os
from pathlib import Path
import subprocess
import sys
import tempfile
import time
import urllib.request

MOCK = """#!/usr/bin/env python3
import sys,time,signal,os
from pathlib import Path
def log(s): print(s,file=sys.stderr,flush=True)
signal.signal(signal.SIGINT,lambda *a:sys.exit(0))
args=sys.argv[1:]
if args==['doctor']:
 print('station   mock0 (mock), tested')
 print('mode      shared')
 print('channels  6 ok, 44 ok, 149 ok')
 print('ready')
elif args==['radio','up']:
 if Path(os.environ['HOME'],'channel-test').exists() and Path(os.environ['HOME'],'profile').read_text()!='temporary':
  log('owly: Your Wi-Fi network is on 5240 MHz, but AirDrop can only share channel 6, 44 or 149 with it.')
  sys.exit(1)
 log('awdl0 is up: fe80::1%awdl0 (02:00:00:00:00:01). Ctrl-C takes it down.')
 while True: time.sleep(.2)
elif args==['radio','peers']:
 print('02:00:00:00:00:02 rssi=-30')
elif args[0]=='browse':
 with Path(os.environ['HOME'],'browse.log').open('a') as f: f.write('browse\\n')
 print('ABCDEF123456   "Test-iPhone" ([fe80::2%4]:8770)')
elif args[0]=='receive':
 log('receiving as "Test-PC" (abc) on [fe80::1]:8771, flags 0x89')
 while not Path(os.environ['HOME'],'offer').exists(): time.sleep(.1)
 log('"Test-iPhone" ("iPhone") wants to send:')
 log('  "test.jpg" public.jpeg')
 print('accept? [y/N] ',end='',file=sys.stderr,flush=True)
 if sys.stdin.readline().strip()=='y':
  path=Path(args[args.index('--dir')+1],'test.jpg')
  path.write_bytes(b'fake photo')
  print(path,flush=True)
 while True: time.sleep(.2)
elif args[0]=='send':
 assert args[1:3]==['--mac','02:00:00:00:00:02'],args
 log('accepted')
 log('4 / 4 bytes')
 print('delivered')
else: sys.exit(1)
"""

NMCLI = r"""#!/usr/bin/env python3
import sys,os
from pathlib import Path
root=Path(os.environ['HOME'])
active=root/'profile'
name=root/'temporary-name'
args=sys.argv[1:]
original='11111111-1111-1111-1111-111111111111'
temporary='22222222-2222-2222-2222-222222222222'
assert args[:5]==['--wait','20','--terse','--escape','yes'],args
args=args[5:]
with (root/'nmcli.log').open('a') as f: f.write(repr(args)+'\n')
if args[:2]==['--fields','IN-USE,SSID,BSSID,CHAN,SIGNAL,SECURITY']:
 assert args[2:7]==['device','wifi','list','ifname','mock0']
 current=active.read_text()
 print(('' if current=='temporary' else '*')+r':Mesh\:Test:AA\:BB\:CC\:DD\:EE\:48:48:80:WPA2')
 if not (root/'no-candidate').exists():
  print(('*' if current=='temporary' else '')+r':Mesh\:Test:AA\:BB\:CC\:DD\:EE\:06:6:75:WPA2')
  print(r':Mesh\:Test:AA\:BB\:CC\:DD\:EE\:44:44:50:WPA2')
  print(r':Other:AA\:BB\:CC\:DD\:EE\:07:6:99:WPA2')
  print(r':Mesh\:Test:AA\:BB\:CC\:DD\:EE\:08:6:99:--')
elif args==['--fields','UUID,DEVICE','connection','show','--active']:
 print((temporary if active.read_text()=='temporary' else original)+':mock0')
elif args[:4]==['connection','clone','--temporary','uuid']:
 assert args[4]==original and args[5].startswith('OpenDrop-AirDrop-')
 name.write_text(args[5])
elif args[:4]==['connection','modify','--temporary','id']:
 assert args[4]==name.read_text() and args[-2:]==['802-11-wireless.bssid','AA:BB:CC:DD:EE:06']
 assert args[5:]==['connection.autoconnect','no','802-11-wireless.band','','802-11-wireless.channel','','802-11-wireless.bssid','AA:BB:CC:DD:EE:06'],args
elif args[:3]==['connection','up','id']:
 assert args[3]==name.read_text() and args[4:]==['ifname','mock0','ap','AA:BB:CC:DD:EE:06']
 active.write_text('temporary')
 if (root/'activation-fails').exists():
  print('Test: WLAN-Verbindung konnte nicht aktiviert werden.',file=sys.stderr)
  sys.exit(2)
elif args[:3]==['connection','up','uuid']:
 assert args[3:]==[original,'ifname','mock0']
 active.write_text('original')
elif args[:4]==['--get-values','connection.uuid','connection','show']:
 assert args[4:]==['id',name.read_text()]
 print(temporary)
elif args==['connection','delete','uuid',temporary]:
 assert active.read_text()=='original'
 name.unlink()
else: raise AssertionError(args)
"""

server = Path(sys.argv[1]).resolve()
with tempfile.TemporaryDirectory() as tmp:
    root = Path(tmp)
    mock = root / ".local/bin/owly-ios10"
    mock.parent.mkdir(parents=True)
    mock.write_text(MOCK)
    mock.chmod(0o755)
    cert = root / "probe.pem"
    subprocess.run(["openssl", "req", "-x509", "-newkey", "rsa:1024", "-nodes", "-days", "1",
                    "-subj", "/CN=OpenDrop test", "-keyout", str(root/"key.pem"), "-out", str(cert)],
                   check=True, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
    expected_pin = hashlib.sha256(ssl.PEM_cert_to_DER_cert(cert.read_text())).hexdigest()
    openssl = mock.parent / "openssl"
    openssl.write_text("""#!/usr/bin/env python3
import sys,os
from pathlib import Path
assert sys.argv[1:4] == ['s_client','-connect','[fe80::0000:00ff:fe00:0002%awdl0]:8770'],sys.argv
print(Path(os.environ['HOME'],'probe.pem').read_text())
""")
    openssl.chmod(0o755)
    nmcli = mock.parent / "nmcli"
    nmcli.write_text(NMCLI)
    nmcli.chmod(0o755)
    (root/"profile").write_text("original")
    inbox = root / "inbox"
    inbox.mkdir()
    env = dict(os.environ, HOME=tmp, XDG_STATE_HOME=tmp, XDG_DATA_HOME=tmp,
               PATH=str(mock.parent)+os.pathsep+os.environ["PATH"], OpenDrop__Port="5197", OpenDrop__Inbox=str(inbox), OpenDrop__FriendDirectory=str(root/"config"))
    url = "http://127.0.0.1:5197"
    def api(path, body=None, raw=None):
        headers = {"X-OpenDrop-UI":"nearby"}
        if raw is not None:
            data=raw; headers["Content-Type"]="application/octet-stream"
        elif body is not None:
            data=json.dumps(body).encode(); headers["Content-Type"]="application/json"
        else: data=None
        with urllib.request.urlopen(urllib.request.Request(url+path,data=data,headers=headers),timeout=4) as response:
            result=response.read()
            return json.loads(result) if result else None
    def wait(path, predicate):
        for _ in range(100):
            try:
                result=api(path)
                if predicate(result): return result
            except OSError: pass
            time.sleep(.15)
        raise AssertionError("Timed out: "+path)
    with (root/"server.log").open("w+") as log:
        proc=subprocess.Popen([str(server)],env=env,stdout=log,stderr=log)
        try:
            live="/owner/airdrop/live"
            wait(live,lambda s:s["available"] and not s["enabled"])
            assert api("/owner/airdrop")["state"]=="ready"
            api("/owner/airdrop/enabled",{"enabled":True})
            peers=wait(live,lambda s:not s["scanning"] and s["peers"])["peers"]
            assert (root/"browse.log").read_text().splitlines()==["browse"]
            assert not (root/"nmcli.log").exists()
            assert any(p["name"]=="Test-iPhone" and p["confirmed"] for p in peers)
            assert any(p["id"]=="02:00:00:00:00:02" for p in peers)
            import urllib.error
            try:
                api("/owner/airdrop/certificate/inspect?peer=02%3A00%3A00%3A00%3A00%3A03", {})
                raise AssertionError("Unexpected certificate probe of unknown peer")
            except urllib.error.HTTPError as error:
                assert error.code == 409
            probe = api("/owner/airdrop/certificate/inspect?peer=02%3A00%3A00%3A00%3A00%3A02", {})
            assert probe == {"pin":expected_pin,"matchesLocalCertificate":False},probe
            assert api("/owner/airdrop/legacy")=={"enabled":False,"pin":""}
            (root/"iphone5-cert.pem").write_text(cert.read_text())
            assert api("/owner/airdrop/certificate/local",{}) == {"pin":expected_pin,"matchesLocalCertificate":True}
            probe = api("/owner/airdrop/certificate/inspect?peer=02%3A00%3A00%3A00%3A00%3A02", {})
            assert probe["matchesLocalCertificate"]
            assert api("/owner/airdrop/legacy")=={"enabled":False,"pin":""}
            print("AirDrop legacy certificate inspection: exact AWDL peer, local match, no automatic trust passed")
            (root/"offer").touch()
            request=wait(live,lambda s:s["request"] is not None)["request"]
            api("/owner/airdrop/request",{"id":request["id"],"accept":True})
            wait("/owner/invitation",lambda s:any(r["method"]=="AirDrop" for r in s["receipts"]))
            assert (inbox/"test.jpg").read_bytes()==b"fake photo"
            api("/owner/airdrop/send?peer=02%3A00%3A00%3A00%3A00%3A02&name=send.jpg",raw=b"data")
            wait(live,lambda s:s["sendStatus"]=="Datei gesendet.")
            api("/owner/airdrop/enabled",{"enabled":False})
            wait(live,lambda s:not s["enabled"] and not s["stopping"])
            (root/"channel-test").touch()
            api("/owner/airdrop/enabled",{"enabled":True})
            wait(live,lambda s:s["ready"] and "Kanal 6" in s["status"] and not s["scanning"] and s["peers"])
            assert (root/"browse.log").read_text().splitlines()==["browse","browse"]
            assert (root/"profile").read_text()=="temporary"
            api("/owner/airdrop/enabled",{"enabled":False})
            wait(live,lambda s:not s["enabled"] and not s["stopping"])
            assert (root/"profile").read_text()=="original" and not (root/"temporary-name").exists()
            # No compatible access point: never modify the profile.
            (root/"no-candidate").touch()
            api("/owner/airdrop/enabled",{"enabled":True})
            wait(live,lambda s:not s["enabled"] and not s["stopping"] and s["channelSwitchSuggested"])
            assert "Kein geeigneter Zugangspunkt" in api(live)["status"]
            assert not (root/"temporary-name").exists()
            (root/"no-candidate").unlink()
            # Activation can fail after Wi-Fi has already moved: rollback.
            (root/"activation-fails").touch()
            api("/owner/airdrop/enabled",{"enabled":True})
            wait(live,lambda s:not s["enabled"] and not s["stopping"] and s["channelSwitchSuggested"])
            assert (root/"profile").read_text()=="original" and not (root/"temporary-name").exists()
            assert "Exit-Code 2" in api(live)["status"] and "Test: WLAN-Verbindung" in api(live)["status"]
            print("AirDrop activation: automatic scan, automatic channel switch, restoration, no candidate, activation failure passed")
            print("AirDrop integration: radio, discovery, confirmation, receive, send, shutdown passed")
        except Exception:
            log.seek(0)
            print(log.read(),file=sys.stderr)
            raise
        finally:
            proc.terminate()
            try: proc.wait(timeout=15)
            except subprocess.TimeoutExpired: proc.kill();proc.wait()
