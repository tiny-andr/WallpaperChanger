"""Checks for tools/build_dist.py that do not need dotnet or Inno Setup.

The full pipeline is exercised by running the script itself; these tests pin
the manifest schema/size/hash and the rule that dist/ only ever holds the
generated deliverables.
"""
from __future__ import annotations

import hashlib
import json
import shutil
import tempfile
import unittest
from pathlib import Path

from tools import build_dist


class BuildDistTests(unittest.TestCase):
    def tmpdir(self) -> Path:
        root = Path(tempfile.mkdtemp(prefix="wc-build-dist-"))
        self.addCleanup(lambda: shutil.rmtree(root, ignore_errors=True))
        return root

    def test_versioned_installer_name(self):
        self.assertEqual(
            build_dist.setup_file_name("3.0.4"), "WallpaperChanger-v3.0.4-win-x64.exe"
        )
        for bad in ("v3.0.4", "3.0", "3.0.4-beta", "../3.0.4", ""):
            with self.subTest(bad=bad), self.assertRaises(build_dist.BuildError):
                build_dist.setup_file_name(bad)

    def test_manifest_describes_exact_installer_bytes(self):
        tmp = self.tmpdir()
        payload = b"MZ fake installer payload " * 97
        installer = tmp / "WallpaperChanger-v1.2.3-win-x64.exe"
        installer.write_bytes(payload)

        manifest = build_dist.build_manifest(
            "1.2.3", "\r\n  - first fix\r\n - second fix \r\n", installer
        )

        self.assertEqual(manifest["version"], "1.2.3")
        self.assertEqual(manifest["notes"], "- first fix\n - second fix")
        self.assertEqual(
            manifest["page_url"],
            "https://github.com/tiny-andr/WallpaperChanger/releases/tag/v1.2.3",
        )
        asset = manifest["assets"]["windows-x64"]
        self.assertEqual(
            asset,
            {
                "name": "WallpaperChanger-v1.2.3-win-x64.exe",
                "url": "https://github.com/tiny-andr/WallpaperChanger/releases/download/"
                "v1.2.3/WallpaperChanger-v1.2.3-win-x64.exe",
                "size": len(payload),
                "sha256": hashlib.sha256(payload).hexdigest(),
            },
        )

    def test_write_manifest_round_trips_unicode_notes(self):
        tmp = self.tmpdir()
        installer = tmp / "WallpaperChanger-v1.2.3-win-x64.exe"
        installer.write_bytes(b"setup")
        manifest = build_dist.build_manifest("1.2.3", "- 修复问题\n- 优化流畅度", installer)
        out = tmp / "latest.json"

        build_dist.write_manifest(out, manifest)

        raw = out.read_bytes()
        self.assertNotIn(b"\r\n", raw)
        text = raw.decode("utf-8")
        self.assertIn("修复问题", text)  # readable UTF-8, not \u escapes
        self.assertEqual(json.loads(text), manifest)

    def test_prepare_dist_replaces_old_generated_deliverables(self):
        dist = self.tmpdir() / "dist"
        dist.mkdir()
        (dist / "WallpaperChanger-v3.0.3-win-x64.exe").write_bytes(b"old versioned")
        (dist / "WallpaperChanger-v3.0.4-win-x64.exe").write_bytes(b"new versioned")
        (dist / "latest.json").write_text("{}", encoding="utf-8")

        build_dist.prepare_dist(dist)

        self.assertEqual(list(dist.iterdir()), [])

    def test_prepare_dist_refuses_legacy_or_noncanonical_names(self):
        for name in (
            "WallpaperChanger-Setup-3.0.4.exe",
            "WallpaperChanger-Setup.exe",
            "WallpaperChanger-3.0.4-win-x64.exe",
            "WallpaperChanger-v3.0.4.exe",
            "WallpaperChanger-v3.0.4-windows-x64.exe",
            "WallpaperChanger-v3.0.4-win-x64-Setup.exe",
        ):
            with self.subTest(name=name):
                dist = self.tmpdir() / "dist"
                dist.mkdir()
                misnamed = dist / name
                misnamed.write_bytes(b"not a canonical deliverable")

                with self.assertRaises(build_dist.BuildError):
                    build_dist.prepare_dist(dist)

                self.assertEqual(misnamed.read_bytes(), b"not a canonical deliverable")

    def test_prepare_dist_refuses_foreign_files_without_deleting_anything(self):
        dist = self.tmpdir() / "dist"
        dist.mkdir()
        generated = dist / "WallpaperChanger-v3.0.4-win-x64.exe"
        generated.write_bytes(b"old")
        foreign = dist / "notes.txt"
        foreign.write_text("keep me", encoding="utf-8")
        nested = dist / "subdir"
        nested.mkdir()

        with self.assertRaises(build_dist.BuildError) as ctx:
            build_dist.prepare_dist(dist)

        self.assertIn("notes.txt", str(ctx.exception))
        self.assertIn("subdir", str(ctx.exception))
        self.assertTrue(foreign.is_file())
        self.assertTrue(generated.is_file())
        self.assertTrue(nested.is_dir())

    def test_missing_dist_is_not_an_error(self):
        tmp = self.tmpdir()
        self.assertEqual(build_dist.unexpected_entries(tmp / "dist"), [])
        build_dist.prepare_dist(tmp / "dist")
        self.assertTrue((tmp / "dist").is_dir())


if __name__ == "__main__":
    unittest.main()
