import importlib.util
import io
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

    def test_urls_restricted(self):
        self.assertEqual(updater.checked_url("https://github.com/x"), "https://github.com/x")
        for url in ("http://github.com/x", "https://github.com.evil.example/x", "https://user@github.com/x"):
            with self.assertRaises(RuntimeError):
                updater.checked_url(url)


if __name__ == "__main__":
    unittest.main()
