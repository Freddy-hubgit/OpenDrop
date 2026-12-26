import importlib.util
import io
import hashlib
import os
import subprocess
import sys
import time
import json
import tarfile
import tempfile
import unittest
from pathlib import Path
from unittest.mock import patch

spec = importlib.util.spec_from_file_location("updater", Path(__file__).with_name("update-linux.py"))
updater = importlib.util.module_from_spec(spec)
spec.loader.exec_module(updater)


class Tests(unittest.TestCase):
    def test_refresh_known_desktop(self):
        with tempfile.TemporaryDirectory() as temp:
            home = Path(temp)
            shortcut = home / ".local/share/applications/opendrop.desktop"
            launcher = home / ".local/share/opendrop/dev-server/linux-desktop.py"
            shortcut.parent.mkdir(parents=True)
            launcher.parent.mkdir(parents=True)
            launcher.touch()
            shortcut.write_text(f'[Desktop Entry]\nName=OpenDrop\nExec="{sys.executable}" "{home}/OpenDrop/tools/linux-desktop.py"\nTerminal=false\n')
            with patch.object(updater.Path, "home", return_value=home):
                self.assertTrue(updater.refresh_desktop())
                self.assertIn(str(launcher), shortcut.read_text())
                self.assertIn("Terminal=false", shortcut.read_text())
                self.assertFalse(updater.refresh_desktop())
                shortcut.write_text("Exec=/usr/bin/other\n")
                self.assertFalse(updater.refresh_desktop())
                self.assertEqual(shortcut.read_text(), "Exec=/usr/bin/other\n")

    def test_select_linux_only(self):
        manifest = {"tag_name": "v1.7.9", "assets": [
            {"name": "OpenDrop-Windows-win-x64.zip", "digest": "sha256:" + "a" * 64, "size": 20}
        ]}
        name = "OpenDrop-Linux-linux-x64.tar.gz"
        self.assertEqual(updater.select_asset(manifest, name), ("v1.7.9", None))
        asset = {"name": name, "digest": "sha256:" + "b" * 64, "size": 15}
        manifest["assets"].append(asset)
        self.assertEqual(updater.select_asset(manifest, name), ("v1.7.9", asset))
        asset["digest"] = "not-a-hash"
        with self.assertRaises(ValueError):
            updater.select_asset(manifest, name)

    def test_archive_cannot_escape(self):
        with tempfile.TemporaryDirectory() as temp:
            root = Path(temp)
            archive = root / "evil.tar.gz"
            with tarfile.open(archive, "w:gz") as tar:
                info = tarfile.TarInfo("../outside")
                info.size = 3
                tar.addfile(info, io.BytesIO(b"bad"))
            with self.assertRaises(tarfile.FilterError):
                updater.extract(archive, root / "stage")
            self.assertFalse((root / "outside").exists())

    def test_archive_extract(self):
        with tempfile.TemporaryDirectory() as temp:
            root = Path(temp)
            archive = root / "safe.tar.gz"
            with tarfile.open(archive, "w:gz") as tar:
                info = tarfile.TarInfo("owner.html")
                info.size = 2
                tar.addfile(info, io.BytesIO(b"ok"))
            updater.extract(archive, root / "stage")
            self.assertEqual((root / "stage/owner.html").read_bytes(), b"ok")

    def test_installed_version(self):
        with tempfile.TemporaryDirectory() as temp:
            directory = Path(temp)
            (directory / "OpenDrop.Server.deps.json").write_text(json.dumps({
                "libraries": {"OpenDrop.Server/1.7.9": {"type": "project"}, "QRCoder/1.8.1": {"type": "package"}}
            }))
            self.assertEqual(updater.installed_version(directory), "1.7.9")

    def test_swap_and_backup(self):
        with tempfile.TemporaryDirectory() as temp:
            root = Path(temp)
            installed, staging = root / "dev-server", root / "staging"
            installed.mkdir()
            staging.mkdir()
            (installed / "old").touch()
            (staging / "new").touch()
            with patch.object(updater, "require_stopped"):
                backup = updater.replace_installation(installed, staging)
            self.assertTrue((installed / "new").is_file())
            self.assertTrue((backup / "old").is_file())

    def test_swap_failure_restores_old_installation(self):
        with tempfile.TemporaryDirectory() as temp:
            root = Path(temp)
            installed, staging = root / "dev-server", root / "missing"
            installed.mkdir()
            (installed / "old").touch()
            with patch.object(updater, "require_stopped"), self.assertRaises(FileNotFoundError):
                updater.replace_installation(installed, staging)
            self.assertTrue((installed / "old").is_file())

    def test_verified_copy_rejects_bad_hash(self):
        with tempfile.TemporaryDirectory() as temp:
            root = Path(temp)
            source = root / "packet"
            source.write_bytes(b"test")
            with self.assertRaises(RuntimeError):
                updater.verified_copy(source, root / "bad", "sha256:" + "0" * 64)
            updater.verified_copy(source, root / "valid", "sha256:" + hashlib.sha256(b"test").hexdigest())
            self.assertEqual((root / "valid").read_bytes(), b"test")

    def test_app_install_waits_for_shutdown_and_restarts(self):
        with tempfile.TemporaryDirectory() as temp:
            home = Path(temp)
            root = home / ".local/share/opendrop"
            base = root / "dev-server"
            base.mkdir(parents=True)
            def deps(directory, version):
                (directory / "OpenDrop.Server.deps.json").write_text(json.dumps({
                    "libraries": {f"OpenDrop.Server/{version}": {"type": "project"}}
                }))
            deps(base, "1.8.1")
            old = base / "OpenDrop.Server"
            old.write_text("#!/bin/sh\nwhile :; do sleep 0.1; done\n")
            old.chmod(0o755)
            stage = home / "fixture"
            (stage / "quickshare").mkdir(parents=True)
            deps(stage, "1.8.2")
            for name in ("owner.html", "OpenDrop.Server.dll", "update-linux.py"):
                (stage / name).write_text("new")
            new = stage / "OpenDrop.Server"
            name = updater.target()
            new.write_text("#!/bin/sh\nprintf '%s\\n' '" + json.dumps({"Platform": "Linux", "AssetName": name}) + "'\n")
            new.chmod(0o755)
            (stage / "quickshare/OpenDrop.QuickShare").touch(mode=0o755)
            archive = home / name
            with tarfile.open(archive, "w:gz") as tar:
                tar.add(stage, arcname=".")
            job = root / "update-jobs/test"
            job.mkdir(parents=True, mode=0o700)
            desktop = home / ".local/share/applications/opendrop.desktop"
            desktop.parent.mkdir(parents=True)
            desktop.touch()
            binary = home / "bin"
            binary.mkdir()
            gio = binary / "gio"
            gio.write_text('#!/bin/sh\nprintf "%s" "$2" > "$HOME/restarted"\n')
            gio.chmod(0o755)
            env = dict(os.environ, HOME=str(home), PATH=str(binary) + ":" + os.environ["PATH"])
            server = subprocess.Popen([str(old)], stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
            helper = None
            try:
                (job / "job.json").write_text(json.dumps({
                    "archive": str(archive), "version": "1.8.2",
                    "digest": "sha256:" + hashlib.sha256(archive.read_bytes()).hexdigest(),
                    "pid": server.pid
                }))
                helper = subprocess.Popen([sys.executable, str(Path(updater.__file__).resolve()), "--app-job", str(job)],
                                          env=env, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
                deadline = time.monotonic() + 10
                while not (job / "ready").exists() and helper.poll() is None and time.monotonic() < deadline:
                    time.sleep(.05)
                self.assertTrue((job / "ready").exists(), (job / "error").read_text() if (job / "error").exists() else "no ready")
                self.assertEqual(updater.installed_version(base), "1.8.1")
                (job / "commit").touch()
                time.sleep(.4)
                self.assertEqual(updater.installed_version(base), "1.8.1")
                server.terminate()
                server.wait(timeout=5)
                self.assertEqual(helper.wait(timeout=10), 0)
                self.assertEqual(updater.installed_version(base), "1.8.2")
                backups = list(root.glob("dev-server.backup-*"))
                self.assertEqual(len(backups), 1)
                self.assertEqual(updater.installed_version(backups[0]), "1.8.1")
                self.assertEqual((home / "restarted").read_text(), str(desktop))
                self.assertIn("1.8.2", (root / "last-update.json").read_text())
            finally:
                for process in (server, helper):
                    if process is not None and process.poll() is None:
                        process.terminate()
                        process.wait(timeout=5)

    def test_urls_restricted(self):
        self.assertEqual(updater.checked_url("https://github.com/x"), "https://github.com/x")
        for url in ("http://github.com/x", "https://github.com.evil.example/x", "https://user@github.com/x"):
            with self.assertRaises(RuntimeError):
                updater.checked_url(url)


if __name__ == "__main__":
    unittest.main()

