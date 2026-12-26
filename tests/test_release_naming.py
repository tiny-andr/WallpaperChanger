"""Static contract for the canonical Windows installer asset name.

Rule: <product>-v<version>-<platform>-<arch>.exe. The Inno script, Python
release builder and in-app updater must agree, because latest.json names an
asset that all three validate or produce.
"""
from __future__ import annotations

import re
import unittest
from pathlib import Path

from tools import build_dist

REPO_ROOT = Path(__file__).resolve().parent.parent
ISS = REPO_ROOT / "tools" / "WallpaperChanger.iss"
UPDATER = REPO_ROOT / "native" / "WallpaperChanger" / "Updater.cs"

CANONICAL = "WallpaperChanger-v3.0.4-win-x64.exe"


class InstallerNamingContractTests(unittest.TestCase):
    def test_builder_produces_canonical_name(self):
        builder = vars(build_dist)
        self.assertEqual(builder.get("PRODUCT_NAME"), "WallpaperChanger")
        self.assertEqual(builder.get("INSTALLER_PLATFORM"), "win-x64")
        self.assertEqual(build_dist.setup_file_name("3.0.4"), CANONICAL)
        self.assertIsNotNone(build_dist.SETUP_RE.fullmatch(CANONICAL))
        for bad in (
            "WallpaperChanger-Setup-3.0.4.exe",
            "WallpaperChanger-Setup.exe",
            "WallpaperChanger-3.0.4-win-x64.exe",
            "WallpaperChanger-v3.0.4.exe",
            "WallpaperChanger-v3.0.4-win-x64-Setup.exe",
        ):
            self.assertIsNone(build_dist.SETUP_RE.fullmatch(bad), bad)

    def test_inno_output_expands_to_the_same_name(self):
        iss = ISS.read_text(encoding="utf-8")
        matches = re.findall(
            r"(?m)^OutputBaseFilename=(WallpaperChanger-v\{#MyAppVersion\}-win-x64)\s*$", iss
        )
        self.assertEqual(matches, ["WallpaperChanger-v{#MyAppVersion}-win-x64"])
        expanded = matches[0].replace("{#MyAppVersion}", "3.0.4") + ".exe"
        self.assertEqual(expanded, build_dist.setup_file_name("3.0.4"))

    def test_updater_derives_and_enforces_the_same_name(self):
        src = UPDATER.read_text(encoding="utf-8")
        product = re.search(r'public const string ProductName = "([^"]+)";', src)
        platform = re.search(r'public const string InstallerPlatform = "([^"]+)";', src)
        assert product is not None and platform is not None, (
            "Updater.cs must define ProductName and InstallerPlatform constants"
        )
        builder = vars(build_dist)
        self.assertEqual(product.group(1), builder.get("PRODUCT_NAME"))
        self.assertEqual(platform.group(1), builder.get("INSTALLER_PLATFORM"))
        self.assertIn(
            'return ProductName + "-v" + NormalizeVersion(version) + "-" + InstallerPlatform + ".exe";',
            src,
        )
        # Parsing rejects a manifest whose asset name is not canonical for its version.
        self.assertIn(
            "if (!string.Equals(info.AssetName, CanonicalInstallerName(info.Version), StringComparison.Ordinal))",
            src,
        )
        # Download validates again, uses only that name, and cleans only that family.
        self.assertIn("string expectedName = CanonicalInstallerName(info.Version);", src)
        self.assertIn(
            "if (!string.Equals(info.AssetName, expectedName, StringComparison.Ordinal))",
            src,
        )
        self.assertIn("string name = expectedName;", src)
        self.assertIn("Directory.GetFiles(dir, ProductName + \"-v*.exe\")", src)


if __name__ == "__main__":
    unittest.main()
