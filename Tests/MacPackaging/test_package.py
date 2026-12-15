"""Offline bundle structure tests. Run python3 Tests/MacPackaging/test_package.py."""
import json
from pathlib import Path
import struct
import sys
import tempfile
import unittest
import zipfile

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "Mac/Packaging"))
import package


class BundleTests(unittest.TestCase):
    def setUp(self):
        directory = tempfile.TemporaryDirectory()
        self.addCleanup(directory.cleanup)
        self.root = Path(directory.name)

    def test_real_chrome_resources_and_icon(self):
        package.extension(self.root)
        folder = self.root / "Chrome"
        chrome = json.loads((folder / "manifest.json").read_text("utf-8-sig"))
        self.assertTrue((folder / chrome["background"]["service_worker"]).exists())
        self.assertEqual(chrome["version"], package.VERSION)
        self.assertNotIn("cookies", chrome["permissions"])
        icns = package.icon()
        self.assertEqual(struct.unpack_from(">4sI", icns), (b"icns", len(icns)))
        self.assertIn(b"ic08", icns)

    def test_mach_o_checks(self):
        host = self.root / "FlowGet"
        host.write_bytes(struct.pack("<II", 0xFEEDFACF, package.CPU["osx-x64"]))
        package.check_architecture(host, "osx-x64")
        with self.assertRaises(RuntimeError):
            package.check_architecture(host, "osx-arm64")
        host.write_bytes(struct.pack(">II", 0xCAFEBABE, 2) +
                         b"".join(struct.pack(">I16x", cpu) for cpu in package.CPU.values()))
        for rid in package.CPU:
            package.check_architecture(host, rid)
        host.write_bytes(b"MZ")
        with self.assertRaises(RuntimeError):
            package.check_architecture(host, "osx-x64")

    def test_permissions_and_determinism(self):
        stage = self.root / "stage"
        macos = stage / "FlowGet.app/Contents/MacOS"
        macos.mkdir(parents=True)
        for name in ("FlowGet", "createdump", "libAvaloniaNative.dylib", "FlowGet.dll"):
            (macos / name).write_bytes(b"test")
        first, second = self.root / "a.zip", self.root / "b.zip"
        package.zip_app(stage, first)
        package.zip_app(stage, second)
        self.assertEqual(first.read_bytes(), second.read_bytes())
        with zipfile.ZipFile(first) as archive:
            for entry in archive.infolist():
                self.assertEqual(entry.create_system, 3)
                mode = entry.external_attr >> 16
                self.assertEqual(mode & 0o777, 0o644 if entry.filename.endswith(".dll") else 0o755)


if __name__ == "__main__":
    unittest.main()
