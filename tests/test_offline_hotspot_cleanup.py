"""Exercise the real packaged server's shared stop/recovery code without Wi-Fi."""
import json
import os
from pathlib import Path
import subprocess
import sys
import tempfile
import time
import urllib.request

APP = Path(sys.argv[1]).resolve()
ORIGINAL = "fdae915c-05cc-482b-bfca-c927ba155849"
HOTSPOT = "f320fb7c-627b-44c9-9a68-243af4ec34a3"
FAKE = r'''#!/usr/bin/env python3
import json, os, sys
from pathlib import Path
path = Path(os.environ["MOCK_NM_STATE"])
state = json.loads(path.read_text())
orig, hot = state["original"], state["hotspot"]
a = sys.argv[1:]
if a[:2] == ["--wait", "25"]:
    a = a[2:]
def record(action):
    state["actions"].append(action)
    path.write_text(json.dumps(state))
if a == ["-g", "UUID", "connection", "show"]:
    record("list")
    print(orig)
    if state["exists"]:
        print(hot)
elif a == ["-g", "connection.id", "connection", "show", "uuid", hot] and state["exists"]:
    record("verify")
    print("OpenDrop-abcdef")
elif a == ["connection", "down", "uuid", hot] and state["exists"]:
    if state["active"] != hot:
        sys.exit(10)
    state["active"] = "--"
    record("down")
elif a == ["connection", "delete", "uuid", hot] and state["exists"]:
    state["exists"] = False
    record("delete")
elif a == ["-g", "GENERAL.CON-UUID", "device", "show", "wlp-test"]:
    record("check")
    print(state["active"])
elif a == ["connection", "up", "uuid", orig, "ifname", "wlp-test"]:
    state["active"] = orig
    record("restore")
else:
    sys.exit(2)
'''

def run_case(label, exists, active, expected):
    with tempfile.TemporaryDirectory() as directory:
        root = Path(directory)
        config = root / "config"
        config.mkdir()
        (root / "home").mkdir()
        bin_dir = root / "bin"
        bin_dir.mkdir()
        fake = bin_dir / "nmcli"
        fake.write_text(FAKE)
        fake.chmod(0o755)
        state = root / "state.json"
        state.write_text(json.dumps(dict(original=ORIGINAL, hotspot=HOTSPOT,
            exists=exists, active=active, actions=[])))
        journal = config / "offline-hotspot.json"
        journal.write_text(json.dumps(dict(Interface="wlp-test", Id=HOTSPOT, Original=ORIGINAL)))
        env = dict(os.environ, HOME=str(root / "home"), XDG_CONFIG_HOME=str(config),
                   MOCK_NM_STATE=str(state), PATH=str(bin_dir) + os.pathsep + os.environ["PATH"])
        with (root / "server.log").open("w+") as log:
            p = subprocess.Popen([str(APP), "--OpenDrop:Port=5199",
                f"--OpenDrop:FriendDirectory={config}"], env=env, stdout=log, stderr=log)
            try:
                url = "http://127.0.0.1:5199/owner/offline/"
                for _ in range(60):
                    try:
                        with urllib.request.urlopen(url + "status", timeout=1) as response:
                            status = json.load(response)
                        break
                    except OSError:
                        if p.poll() is not None:
                            raise RuntimeError("Server exited")
                        time.sleep(.5)
                else:
                    raise RuntimeError("Server not reachable")
                assert not status["active"] and not status["ready"] and status["recoveryError"] is None, status
                assert not journal.exists()
                with urllib.request.urlopen(urllib.request.Request(url + "stop", method="POST",
                        headers={"X-OpenDrop-UI": "nearby"}), timeout=5) as response:
                    assert not json.load(response)["active"]
                result = json.loads(state.read_text())
                assert not result["exists"] and result["active"] == ORIGINAL, result
                assert result["actions"] == expected, result
                print(label + ": OK", flush=True)
            except Exception:
                log.seek(0)
                print(log.read())
                raise
            finally:
                p.terminate()
                try:
                    p.wait(timeout=10)
                except subprocess.TimeoutExpired:
                    p.kill()
                    p.wait()

run_case("Active hotspot recovered", True, HOTSPOT,
         ["list", "verify", "down", "delete", "check", "restore"])
run_case("Manually stopped hotspot recovered", True, "--",
         ["list", "verify", "delete", "check", "restore"])
run_case("Manually deleted hotspot recovered", False, "--", ["list", "check", "restore"])
run_case("Already restored WLAN kept", False, ORIGINAL, ["list", "check"])
