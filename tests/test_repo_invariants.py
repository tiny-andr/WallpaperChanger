"""Regression tests for tools/check_repo.py.

Each rejected fixture mirrors a mismatch that actually shipped in this repo:
the Chinese README stayed at v0.0.1 through later releases, the installer and
project carried hand-copied versions, and AGENTS.md claimed there was no test
project after tests/ had landed.
"""
from __future__ import annotations

import shutil
import tempfile
import unittest
from pathlib import Path

from tools import check_repo

REPO_ROOT = Path(__file__).resolve().parent.parent

GOOD_ISS = (
    '#define MyAppVersionFile FileOpen(AddBackslash(SourcePath) + "..\\version.txt")\n'
    "#define MyAppVersion Trim(FileRead(MyAppVersionFile))\n"
    "#expr FileClose(MyAppVersionFile)\n"
    "OutputDir=..\\dist\n"
    "OutputBaseFilename=WallpaperChanger-v{#MyAppVersion}-win-x64\n"
    'Source: "..\\native\\WallpaperChanger\\bin\\Release\\net8.0-windows\\win-x64\\publish\\{#MyAppExe}"; DestDir: "{app}"\n'
)

GOOD = {
    "version.txt": "4.2.0\n",
    "native/WallpaperChanger/WallpaperChanger.csproj": """<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <Version>$([System.IO.File]::ReadAllText('$(MSBuildThisFileDirectory)..\\..\\version.txt').Trim())</Version>
    <FileVersion>$(Version).0</FileVersion>
    <AssemblyVersion>$(Version).0</AssemblyVersion>
  </PropertyGroup>
</Project>
""",
    "tools/WallpaperChanger.iss": GOOD_ISS,
    ".gitignore": "bin/\nobj/\ndist/\n",
    "README.md": "> Current version: **v4.2.0**\n",
    "README.zh-CN.md": "> 当前版本：**v4.2.0**\n",
    "AGENTS.md": "最后核实：native AOT 4.2.0。测试见 docs/test-mode.md 与 tests/。\n",
    "tests/test_smoke.py": "",
}


class RepoInvariantTests(unittest.TestCase):
    def fixture(self, **overrides: str) -> Path:
        root = Path(tempfile.mkdtemp(prefix="wc-repo-check-"))
        self.addCleanup(lambda: shutil.rmtree(root, ignore_errors=True))
        files = dict(GOOD)
        for key in overrides:
            files[key] = overrides[key]
        for rel, text in files.items():
            p = root / rel
            p.parent.mkdir(parents=True, exist_ok=True)
            p.write_text(text, encoding="utf-8")
        return root

    def test_repository_itself_passes(self):
        self.assertEqual(check_repo.check(REPO_ROOT), [])

    def test_rejects_chinese_readme_stuck_at_v0_0_1(self):
        # Shipped from v0.0.2 through the early releases; fixed in 50606d7.
        root = self.fixture(**{"README.zh-CN.md": "> 当前版本：**v0.0.1**\n"})
        errors = check_repo.check(root)
        self.assertTrue(any("README.zh-CN.md" in e and "0.0.1" in e for e in errors), errors)

    def test_rejects_hand_copied_csproj_version(self):
        # The v3.0.x rewrite left the legacy csproj behind while the native one
        # moved on; copying a literal version is how that drift starts.
        root = self.fixture(
            **{
                "native/WallpaperChanger/WallpaperChanger.csproj": (
                    "<Project><PropertyGroup><Version>4.1.9</Version>"
                    "<FileVersion>4.1.9.0</FileVersion>"
                    "<AssemblyVersion>4.1.9.0</AssemblyVersion>"
                    "</PropertyGroup></Project>"
                )
            }
        )
        errors = check_repo.check(root)
        self.assertTrue(any("WallpaperChanger.csproj" in e and "version.txt" in e for e in errors), errors)

    def test_rejects_hard_coded_installer_version(self):
        root = self.fixture(
            **{"tools/WallpaperChanger.iss": '#define MyAppVersion "4.1.9"\n'}
        )
        errors = check_repo.check(root)
        self.assertTrue(any("WallpaperChanger.iss" in e for e in errors), errors)

    def test_rejects_installer_output_next_to_script(self):
        # Packing next to the script would drop generated exe files into the source tree.
        root = self.fixture(
            **{
                "tools/WallpaperChanger.iss": GOOD_ISS.replace(
                    "OutputDir=..\\dist", "OutputDir=."
                )
            }
        )
        errors = check_repo.check(root)
        self.assertTrue(any("OutputDir" in e and "dist/" in e for e in errors), errors)

    def test_rejects_noncanonical_installer_output(self):
        canonical = "WallpaperChanger-v{#MyAppVersion}-win-x64"
        for bad in (
            "WallpaperChanger-Setup-{#MyAppVersion}",
            "WallpaperChanger-v{#MyAppVersion}",
            "WallpaperChanger-{#MyAppVersion}-win-x64",
            "WallpaperChanger-v{#MyAppVersion}-windows-x64",
            "WallpaperChanger-v{#MyAppVersion}-win-x64-Setup",
        ):
            with self.subTest(bad=bad):
                root = self.fixture(
                    **{
                        "tools/WallpaperChanger.iss": GOOD_ISS.replace(canonical, bad)
                    }
                )
                errors = check_repo.check(root)
                self.assertTrue(any("OutputBaseFilename" in e for e in errors), errors)

    def test_rejects_installer_packaging_from_removed_root_dir(self):
        root = self.fixture(
            **{
                "tools/WallpaperChanger.iss": GOOD_ISS.replace(
                    "..\\native\\WallpaperChanger\\bin\\Release\\net8.0-windows\\win-x64\\publish\\",
                    "..\\dist_standalone\\",
                )
            }
        )
        errors = check_repo.check(root)
        self.assertTrue(any("publish output" in e for e in errors), errors)

    def test_rejects_dist_not_ignored(self):
        root = self.fixture(**{".gitignore": "bin/\nobj/\n"})
        errors = check_repo.check(root)
        self.assertTrue(any(".gitignore" in e and "dist/" in e for e in errors), errors)

    def test_rejects_agents_claiming_no_tests_after_tests_exist(self):
        # c2ed0dc tracked AGENTS.md saying "无测试工程" after 72c4377 added tests/.
        root = self.fixture(
            **{"AGENTS.md": "最后核实：native AOT 4.2.0。诊断开关是唯一测试手段，无测试工程。\n"}
        )
        errors = check_repo.check(root)
        self.assertTrue(any("AGENTS.md" in e and "test" in e for e in errors), errors)


if __name__ == "__main__":
    unittest.main()
