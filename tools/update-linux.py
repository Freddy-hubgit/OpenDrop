#!/usr/bin/env python3
"""Check or install an official OpenDrop Linux release. Python >= 3.12."""
import argparse
import contextlib
import fcntl
import hashlib
import json
import os
import platform
import re
import shutil
import shlex
import stat
import subprocess
import sys
import tarfile
import tempfile
import time
import urllib.parse
import urllib.request
from datetime import datetime
from pathlib import Path

RELEASES = "https://github.com/Freddy-hubgit/OpenDrop/releases"
MAX_DOWNLOAD = 300 * 1024 * 1024
MAX_EXTRACT = 2 * 1024 * 1024 * 1024
VERSION = re.compile(r"\d+\.\d+\.\d+")
DIGEST = re.compile(r"sha256:[0-9a-f]{64}")
HOSTS = {"github.com", "release-assets.githubusercontent.com", "objects.githubusercontent.com"}


def version_tuple(value):
    if not isinstance(value, str) or not VERSION.fullmatch(value):
        raise ValueError(f"Ungültige Versionsnummer: {value!r}")
    return tuple(map(int, value.split(".")))


def target():
    if platform.system() != "Linux":
        raise RuntimeError("Dieser Updater ist ausschließlich für Linux.")
    arch = {"x86_64": "x64", "amd64": "x64", "aarch64": "arm64", "arm64": "arm64"}.get(platform.machine().lower())
    if arch is None:
        raise RuntimeError("Nicht unterstützte CPU-Architektur.")
    return f"OpenDrop-Linux-linux-{arch}.tar.gz"


def checked_url(url):
    parsed = urllib.parse.urlsplit(url)
    if (parsed.scheme != "https" or parsed.hostname not in HOSTS
            or parsed.port not in (None, 443) or parsed.username or parsed.password):
        raise RuntimeError("Unerwartete Download-Adresse.")
    return url


class SafeRedirect(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, req, fp, code, msg, headers, newurl):
        return super().redirect_request(req, fp, code, msg, headers, checked_url(newurl))


OPENER = urllib.request.build_opener(SafeRedirect())


def get(url):
    request = urllib.request.Request(checked_url(url), headers={"User-Agent": "OpenDrop-Linux-Updater/1.0"})
    return OPENER.open(request, timeout=30)


def load_manifest():
    with get(RELEASES + "/latest/download/OpenDrop-update.json") as response:
        data = response.read(65537)
    if len(data) > 65536:
        raise RuntimeError("Update-Manifest ist zu groß.")
    return json.loads(data.decode("utf-8-sig"))


def select_asset(manifest, name):
    tag = manifest["tag_name"]
    if not isinstance(tag, str) or not tag.startswith("v"):
        raise ValueError("Ungültiger Release-Tag.")
    version_tuple(tag[1:])
    assets = [a for a in manifest["assets"] if a.get("name") == name]
    if not assets:
        return tag, None
    if len(assets) != 1:
        raise ValueError("Mehrdeutiges Updatepaket.")
    asset = assets[0]
    size = asset.get("size")
    digest = asset.get("digest")
    if type(size) is not int or not 0 < size <= MAX_DOWNLOAD or not isinstance(digest, str) or not DIGEST.fullmatch(digest):
        raise ValueError("Ungültige Größe oder SHA-256 im Manifest.")
    return tag, asset


def installed_version(directory):
    deps = directory / "OpenDrop.Server.deps.json"
    if not deps.is_file():
        raise RuntimeError(f"Keine OpenDrop-Linux-Installation in {directory}.")
    data = json.loads(deps.read_text(encoding="utf-8-sig"))
    versions = [key.removeprefix("OpenDrop.Server/") for key, lib in data["libraries"].items()
                if key.startswith("OpenDrop.Server/") and lib.get("type") == "project"]
    if len(versions) != 1:
        raise RuntimeError("Installierte Version konnte nicht ermittelt werden.")
    version_tuple(versions[0])
    return versions[0]


def download(tag, asset, path):
    url = f"{RELEASES}/download/{tag}/{asset['name']}"
    total = 0
    digest = hashlib.sha256()
    with get(url) as response, path.open("xb") as out:
        while chunk := response.read(1024 * 1024):
            total += len(chunk)
            if total > asset["size"]:
                raise RuntimeError("Download größer als im Manifest.")
            digest.update(chunk)
            out.write(chunk)
            print(f"\rDownload: {total * 100 // asset['size']:3}% ", end="", flush=True)
    print()
    if total != asset["size"] or "sha256:" + digest.hexdigest() != asset["digest"]:
        raise RuntimeError("Größe oder SHA-256 stimmt nicht. Update verworfen.")


def extract(path, destination):
    # The data filter rejects absolute/outside paths, unsafe links, devices
    # and dangerous archive permissions. The archive is kept away from the live install.
    destination.mkdir(mode=0o700)
    total = 0
    count = 0
    with tarfile.open(path, "r:gz") as archive:
        for member in archive:
            count += 1
            total += member.size
            if count > 100000 or total > MAX_EXTRACT:
                raise RuntimeError("Entpacktes Update wäre zu groß.")
            archive.extract(member, destination, filter="data")


def validate_stage(directory, name, version):
    required = ("OpenDrop.Server", "OpenDrop.Server.dll", "OpenDrop.Server.deps.json",
                "owner.html", "quickshare/OpenDrop.QuickShare")
    for item in required:
        path = directory / item
        if not path.is_file() or path.is_symlink():
            raise RuntimeError(f"Datei im Update fehlt oder ist ein Link: {item}")
    for item in ("OpenDrop.Server", "quickshare/OpenDrop.QuickShare"):
        if not os.access(directory / item, os.X_OK):
            raise RuntimeError(f"Datei ist nicht ausführbar: {item}")
    if installed_version(directory) != version:
        raise RuntimeError("Paketversion stimmt nicht mit Release überein.")
    result = subprocess.run([str(directory / "OpenDrop.Server"), "--update-target"],
                            cwd=directory, capture_output=True, text=True, timeout=15, check=True)
    detected = json.loads(result.stdout)
    if detected.get("Platform") != "Linux" or detected.get("AssetName") != name:
        raise RuntimeError("Updatepaket gehört nicht zu diesem System.")


def installed_processes(directory):
    # Only inspect processes of the current account; never kill anything.
    directory = directory.resolve()
    matches = []
    for proc in Path("/proc").iterdir():
        if not proc.name.isdecimal():
            continue
        try:
            if proc.stat().st_uid != os.getuid():
                continue
            args = (proc / "cmdline").read_bytes().split(b"\0")
            for arg in args:
                if not arg:
                    continue
                value = Path(os.fsdecode(arg))
                server_file = value.name in ("OpenDrop.Server", "OpenDrop.Server.dll", "OpenDrop.QuickShare")
                if not server_file:
                    continue
                if not value.is_absolute():
                    value = (proc / "cwd").resolve() / value
                if value.resolve().is_relative_to(directory):
                    matches.append(proc.name)
                    break
        except (OSError, ValueError):
            continue
    return matches


def require_stopped(directory):
    active = installed_processes(directory)
    if active:
        raise RuntimeError("Bitte OpenDrop vollständig schließen. Laufende Prozess-IDs: " + ", ".join(active))


@contextlib.contextmanager
def installation_lock(parent):
    path = parent / ".update-linux.lock"
    fd = os.open(path, os.O_CREAT | os.O_RDWR | os.O_NOFOLLOW, 0o600)
    try:
        if not stat.S_ISREG(os.fstat(fd).st_mode):
            raise RuntimeError("Ungültige Update-Sperrdatei.")
        try:
            fcntl.flock(fd, fcntl.LOCK_EX | fcntl.LOCK_NB)
        except BlockingIOError as error:
            raise RuntimeError("Ein anderes OpenDrop-Update läuft bereits.") from error
        yield
    finally:
        os.close(fd)


def replace_installation(directory, staging):
    require_stopped(directory)
    backup = directory.with_name(directory.name + ".backup-" + datetime.now().strftime("%Y%m%d-%H%M%S-%f"))
    directory.rename(backup)
    try:
        staging.rename(directory)
    except BaseException:
        backup.rename(directory)
        raise
    return backup


def write_status(path, message):
    # Atomic replacement; the next application startup sees either complete record.
    temporary = path.with_name(path.name + ".part")
    temporary.write_text(json.dumps({"message": message}, ensure_ascii=False))
    temporary.replace(path)


def verified_copy(source, destination, expected):
    if not DIGEST.fullmatch(expected):
        raise ValueError("Ungültige SHA-256.")
    total = 0
    digest = hashlib.sha256()
    with source.open("rb") as src, destination.open("xb") as dst:
        while chunk := src.read(1024 * 1024):
            total += len(chunk)
            if total > MAX_DOWNLOAD:
                raise RuntimeError("Updatepaket ist zu groß.")
            digest.update(chunk)
            dst.write(chunk)
    if total == 0 or "sha256:" + digest.hexdigest() != expected:
        raise RuntimeError("SHA-256 stimmt nicht. Update verworfen.")


def wait_for_commit(job, timeout=60):
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        if (job / "abort").exists():
            raise RuntimeError("Installation abgebrochen.")
        if (job / "commit").exists():
            return
        time.sleep(0.1)
    raise RuntimeError("Keine Neustartfreigabe erhalten.")


def wait_until_stopped(directory, pid, timeout=60):
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        # The specific process must also disappear even if it is hosted by dotnet.
        try:
            os.kill(pid, 0)
            parent_alive = True
        except ProcessLookupError:
            parent_alive = False
        if not parent_alive and not installed_processes(directory):
            return
        time.sleep(0.25)
    raise RuntimeError("OpenDrop wurde nicht vollständig beendet. Alte Version bleibt erhalten.")


def desktop_exec_arg(value):
    # Desktop Exec arguments require double-quote escaping, not shell quoting.
    value = str(value)
    if any(c in value for c in "\r\n\0%"):
        raise ValueError("Nicht unterstützter Pfad in der Desktop-Verknüpfung.")
    return '"' + value.replace('\\', '\\\\').replace('"', '\\"').replace('$', '\\$').replace('`', '\\`') + '"'


def refresh_desktop():
    """Migrate only the known legacy OpenDrop shortcut, preserving the user's Python environment."""
    home = Path.home()
    shortcut = home / ".local/share/applications/opendrop.desktop"
    launcher = home / ".local/share/opendrop/dev-server/linux-desktop.py"
    if not launcher.is_file() or not shortcut.is_file() or shortcut.is_symlink():
        return False
    old = shortcut.read_text()
    lines = old.splitlines(keepends=True)
    matches = [i for i, line in enumerate(lines) if line.startswith("Exec=")]
    if len(matches) != 1:
        return False
    i = matches[0]
    args = shlex.split(lines[i][5:].strip())
    if len(args) != 2 or Path(args[1]) != home / "OpenDrop/tools/linux-desktop.py":
        return False
    python = Path(args[0])
    if not python.is_absolute() or not python.is_file():
        return False
    lines[i] = "Exec=" + desktop_exec_arg(python) + " " + desktop_exec_arg(launcher) + "\n"
    temporary = shortcut.with_name(shortcut.name + ".part")
    with temporary.open("x") as out:
        out.write("".join(lines))
    temporary.replace(shortcut)
    return True


def install_desktop():
    """Create the standard per-user shortcut from an environment with PySide6 installed."""
    import importlib.util
    if importlib.util.find_spec("PySide6") is None or importlib.util.find_spec("PySide6.QtWebEngineWidgets") is None:
        raise RuntimeError("Installiere PySide6 in der Python-Umgebung des Launchers.")
    home = Path.home()
    launcher = home / ".local/share/opendrop/dev-server/linux-desktop.py"
    if not launcher.is_file():
        raise RuntimeError("OpenDrop muss zuerst installiert werden.")
    shortcut = home / ".local/share/applications/opendrop.desktop"
    shortcut.parent.mkdir(parents=True, exist_ok=True)
    if shortcut.exists():
        if refresh_desktop():
            return 0
        raise RuntimeError("Eine OpenDrop-Verknüpfung existiert bereits; sie bleibt unverändert.")
    icon = home / ".local/share/icons/hicolor/256x256/apps/opendrop.png"
    icon_value = str(icon) if icon.is_file() else "folder-download"
    with shortcut.open("x") as out:
        out.write("[Desktop Entry]\nType=Application\nName=OpenDrop\nExec=" +
                  desktop_exec_arg(sys.executable) + " " + desktop_exec_arg(launcher) +
                  "\nIcon=" + icon_value + "\nTerminal=false\nCategories=Network;\n")
    return 0


def restart_desktop():
    try:
        refresh_desktop()
    except (OSError, ValueError):
        pass
    # Fixed, existing per-user desktop entry, confirmed by the owner.
    # GIO honors its Exec/Path/environment without shell interpolation.
    shortcut = Path.home() / ".local/share/applications/opendrop.desktop"
    gio = shutil.which("gio")
    if not shortcut.is_file() or not gio:
        return False
    try:
        subprocess.run([gio, "launch", str(shortcut)], stdin=subprocess.DEVNULL,
                       stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL,
                       timeout=15, check=True, start_new_session=True)
        return True
    except (OSError, subprocess.SubprocessError):
        return False


def app_install(job):
    """Prepare a verified package while the GUI is open, then swap after shutdown."""
    if os.geteuid() == 0:
        raise RuntimeError("Nicht als root bzw. mit sudo ausführen.")
    root = Path.home() / ".local/share/opendrop"
    base = root / "dev-server"
    job = job.resolve()
    if job.parent != (root / "update-jobs").resolve():
        raise RuntimeError("Ungültiger Update-Auftrag.")
    if job.stat().st_uid != os.getuid() or stat.S_IMODE(job.stat().st_mode) & 0o077:
        raise RuntimeError("Update-Auftrag ist nicht privat.")
    if base.is_symlink():
        raise RuntimeError("Der Installationsordner ist ein symbolischer Link; Abbruch.")

    # Separate from Qt's process group and output pipes so the helper survives
    # a normal server shutdown. No shell, sudo or forced process termination.
    os.setsid()
    with (job / "log.txt").open("a") as log, open(os.devnull, "rb") as null:
        os.dup2(null.fileno(), 0)
        os.dup2(log.fileno(), 1)
        os.dup2(log.fileno(), 2)

    status = root / "last-update.json"
    try:
        spec = json.loads((job / "job.json").read_text())
        name = target()
        version = spec["version"]
        pid = spec["pid"]
        if type(pid) is not int or pid <= 1:
            raise ValueError("Ungültiger Serverprozess.")
        if not Path(f"/proc/{pid}").exists() or str(pid) not in installed_processes(base):
            raise RuntimeError("Kein passender laufender OpenDrop-Server gefunden.")
        with installation_lock(root):
            local = installed_version(base)
            if version_tuple(version) <= version_tuple(local):
                raise RuntimeError("Das Paket ist nicht neuer als die installierte Version.")
            with tempfile.TemporaryDirectory(prefix=".opendrop-update-", dir=root) as temp:
                temp = Path(temp)
                archive, stage = temp / name, temp / "new"
                verified_copy(Path(spec["archive"]), archive, spec["digest"])
                extract(archive, stage)
                validate_stage(stage, name, version)
                if (job / "abort").exists():
                    raise RuntimeError("Installation abgebrochen.")
                (job / "ready").touch()
                wait_for_commit(job)
                wait_until_stopped(base, pid)
                if installed_version(base) != local:
                    raise RuntimeError("Installierte Version hat sich geändert.")
                backup = replace_installation(base, stage)
            write_status(status, f"Version {version} wurde installiert. Sicherung: {backup.name}")
        if not restart_desktop():
            write_status(status, f"Version {version} wurde installiert. Öffne OpenDrop über das App-Symbol. Die alte Version wurde gesichert.")
        return 0
    except (OSError, ValueError, RuntimeError, KeyError, TypeError, tarfile.TarError,
            subprocess.SubprocessError) as error:
        message = f"Update abgebrochen: {error}"
        (job / "error").write_text(message)
        write_status(status, message)
        print(message, flush=True)
        return 1



def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--install", action="store_true", help="Nach expliziter Bestätigung installieren")
    parser.add_argument("--app-job", type=Path, help=argparse.SUPPRESS)
    parser.add_argument("--refresh-desktop", action="store_true", help=argparse.SUPPRESS)
    parser.add_argument("--install-desktop", action="store_true", help="OpenDrop-Verknüpfung erstellen (PySide6 erforderlich)")
    args = parser.parse_args()
    if args.refresh_desktop or args.install_desktop:
        if os.geteuid() == 0:
            raise RuntimeError("Nicht als root bzw. mit sudo ausführen.")
        if args.install_desktop:
            return install_desktop()
        refresh_desktop()
        return 0
    if args.app_job is not None:
        return app_install(args.app_job)
    if os.geteuid() == 0:
        raise RuntimeError("Nicht als root bzw. mit sudo ausführen.")
    name = target()
    base = Path.home() / ".local/share/opendrop/dev-server"
    if base.is_symlink():
        raise RuntimeError("Der Installationsordner ist ein symbolischer Link; Abbruch.")
    local = installed_version(base)
    print(f"Installiert: {local} · Linux\nErwartetes Paket: {name}")
    tag, asset = select_asset(load_manifest(), name)
    remote = tag[1:]
    print(f"Neuester öffentlicher Release: {remote}")
    if asset is None:
        print("Dieser Release enthält kein passendes Linux-Paket. Nichts geändert.")
        return 0
    if version_tuple(remote) <= version_tuple(local):
        print("Kein neueres Linux-Update verfügbar. Nichts geändert.")
        return 0
    print(f"Linux-Update verfügbar: {remote} ({asset['size'] / 1024**2:.1f} MiB)")
    if not args.install:
        print("Zur Installation erneut mit --install starten.")
        return 0
    require_stopped(base)
    if input("OpenDrop geschlossen? Update installieren? [j/N] ").strip().lower() not in ("j", "ja"):
        print("Abgebrochen.")
        return 0
    with installation_lock(base.parent):
        if installed_version(base) != local:
            raise RuntimeError("Die installierte Version hat sich geändert. Erneut prüfen.")
        require_stopped(base)
        with tempfile.TemporaryDirectory(prefix=".opendrop-update-", dir=base.parent) as temp:
            temp = Path(temp)
            archive = temp / name
            stage = temp / "new"
            download(tag, asset, archive)
            print("SHA-256 geprüft. Entpacke und prüfe das Paket …")
            extract(archive, stage)
            validate_stage(stage, name, remote)
            backup = replace_installation(base, stage)
        print(f"Installiert: {remote} · Linux")
        print(f"Sicherung: {backup}")
        print("Starte deine OpenDrop-App wieder über das vorhandene Symbol.")
    return 0


if __name__ == "__main__":
    try:
        sys.exit(main())
    except (OSError, ValueError, RuntimeError, KeyError, TypeError, EOFError,
            tarfile.TarError, subprocess.SubprocessError) as error:
        print(f"Update abgebrochen: {error}", file=sys.stderr)
        sys.exit(1)

