#!/usr/bin/env bash
# Run with the Python build virtual environment activated.
set -euo pipefail

src="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
out="${1:?Usage: Build-Receiver.sh OUTPUT_DIRECTORY}"
mkdir -p -- "$out"
out="$(cd -- "$out" && pwd)"
python="${PYTHON:-python3}"
"$python" -c 'import dbus_next' || { echo "Install dbus-next==0.2.3 in the build environment." >&2; exit 1; }
stage="$(mktemp -d)"
trap 'rm -rf -- "$stage"' EXIT

cp -- "$src/receiver.py" "$src/wifi_mdns.py" "$src/LICENSE-NearShare" "$src/THIRD-PARTY-NOTICES" "$stage/"
cp -a -- "$src/nearshare" "$stage/"
mkdir -p -- "$stage/nearshare/proto"
"$python" -m grpc_tools.protoc -I"$src/protos" --python_out="$stage/nearshare/proto" "$src"/protos/*.proto
"$python" - "$stage/nearshare/proto" <<'PY'
from pathlib import Path
import re
import sys
for p in Path(sys.argv[1]).glob("*_pb2.py"):
    p.write_text(re.sub(r"(?m)^import ([a-z_]+_pb2) as ", r"from . import \1 as ", p.read_text()))
PY

"$python" "$stage/receiver.py" --self-test
"$python" -m PyInstaller --noconfirm --clean --onedir \
    --name OpenDrop.QuickShare \
    --distpath "$out/dist" --workpath "$out/work" --specpath "$out" \
    --collect-submodules zeroconf --collect-submodules dbus_next --copy-metadata dbus-next \
    --add-data "$stage/LICENSE-NearShare:." \
    --add-data "$stage/THIRD-PARTY-NOTICES:." \
    "$stage/receiver.py"

"$out/dist/OpenDrop.QuickShare/OpenDrop.QuickShare" --self-test
