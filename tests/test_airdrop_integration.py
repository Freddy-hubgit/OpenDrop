"""Exercise the actual Linux server with a fake Owly CLI, never real radios."""
import json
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
 print('ready')
elif args==['radio','up']:
 log('awdl0 is up: fe80::1%awdl0 (02:00:00:00:00:01). Ctrl-C takes it down.')
 while True: time.sleep(.2)
elif args==['radio','peers']:
 print('02:00:00:00:00:02 rssi=-30')
elif args[0]=='browse':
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

server = Path(sys.argv[1]).resolve()
with tempfile.TemporaryDirectory() as tmp:
    root = Path(tmp)
    mock = root / ".local/bin/owly-ios10"
    mock.parent.mkdir(parents=True)
    mock.write_text(MOCK)
    mock.chmod(0o755)
    inbox = root / "inbox"
    inbox.mkdir()
    env = dict(os.environ, HOME=tmp, XDG_STATE_HOME=tmp, XDG_DATA_HOME=tmp,
               OpenDrop__Port="5197", OpenDrop__Inbox=str(inbox), OpenDrop__FriendDirectory=str(root/"config"))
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
            wait(live,lambda s:s["ready"])
            api("/owner/airdrop/refresh",{})
            peers=wait(live,lambda s:not s["scanning"] and s["peers"])["peers"]
            assert any(p["name"]=="Test-iPhone" and p["confirmed"] for p in peers)
            assert any(p["id"]=="02:00:00:00:00:02" for p in peers)
            (root/"offer").touch()
            request=wait(live,lambda s:s["request"] is not None)["request"]
            api("/owner/airdrop/request",{"id":request["id"],"accept":True})
            wait("/owner/invitation",lambda s:any(r["method"]=="AirDrop" for r in s["receipts"]))
            assert (inbox/"test.jpg").read_bytes()==b"fake photo"
            api("/owner/airdrop/send?peer=02%3A00%3A00%3A00%3A00%3A02&name=send.jpg",raw=b"data")
            wait(live,lambda s:s["sendStatus"]=="Datei gesendet.")
            api("/owner/airdrop/enabled",{"enabled":False})
            wait(live,lambda s:not s["enabled"] and not s["stopping"])
            print("AirDrop integration: radio, discovery, confirmation, receive, send, shutdown passed")
        except Exception:
            log.seek(0)
            print(log.read(),file=sys.stderr)
            raise
        finally:
            proc.terminate()
            try: proc.wait(timeout=15)
            except subprocess.TimeoutExpired: proc.kill();proc.wait()
