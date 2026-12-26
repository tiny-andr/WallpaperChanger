#!/usr/bin/env python3
"""Build the Windows release deliverables into dist/.

    python tools/build_dist.py [--notes TEXT | --notes-file PATH]
                               [--skip-publish] [--iscc PATH]

Pipeline (intermediates never enter dist/):

  1. dotnet publish native/WallpaperChanger/WallpaperChanger.csproj -c Release -r win-x64
       -> native/WallpaperChanger/bin/Release/net8.0-windows/win-x64/publish/WallpaperChanger.exe
  2. ISCC tools/WallpaperChanger.iss
       -> dist/WallpaperChanger-v<version>-win-x64.exe
  3. dist/latest.json
       -> release manifest read by the built-in updater (version, notes, URL, exact size, SHA-256)

dist/ is reserved for those final deliverables only. Older generated files in
dist/ are replaced on each build; any unexpected entry stops the build instead
of being deleted. --skip-publish reuses the existing publish output to rebuild
just the installer and manifest.
"""
from __future__ import annotations

import argparse
import hashlib
import json
import os
import re
import shutil
import subprocess
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
CSPROJ = ROOT / "native" / "WallpaperChanger" / "WallpaperChanger.csproj"
ISS = ROOT / "tools" / "WallpaperChanger.iss"
DIST = ROOT / "dist"
PUBLISH_DIR = (
    ROOT
    / "native"
    / "WallpaperChanger"
    / "bin"
    / "Release"
    / "net8.0-windows"
    / "win-x64"
    / "publish"
)
APP_EXE = "WallpaperChanger.exe"
PRODUCT_NAME = "WallpaperChanger"
INSTALLER_PLATFORM = "win-x64"
REPO = "tiny-andr/WallpaperChanger"
MANIFEST_NAME = "latest.json"
VERSION_RE = re.compile(r"\d+\.\d+\.\d+")
INSTALLER_FILE_HINT = f"{PRODUCT_NAME}-v<version>-{INSTALLER_PLATFORM}.exe"
SETUP_RE = re.compile(
    re.escape(PRODUCT_NAME) + r"-v\d+\.\d+\.\d+-" + re.escape(INSTALLER_PLATFORM) + r"\.exe"
)


class BuildError(Exception):
    """A build precondition or step failed; the message is user-facing."""


def read_version(root: Path = ROOT) -> str:
    path = root / "version.txt"
    try:
        version = path.read_text(encoding="utf-8").strip()
    except OSError as exc:
        raise BuildError(f"cannot read {path}: {exc}") from exc
    if not VERSION_RE.fullmatch(version):
        raise BuildError(f"{path}: expected one X.Y.Z version, got {version!r}")
    return version


def setup_file_name(version: str) -> str:
    if not VERSION_RE.fullmatch(version):
        raise BuildError(f"invalid version for installer name: {version!r}")
    return f"{PRODUCT_NAME}-v{version}-{INSTALLER_PLATFORM}.exe"


def normalize_notes(notes: str) -> str:
    return notes.replace("\r\n", "\n").replace("\r", "\n").strip()


def _sha256(path: Path) -> str:
    digest = hashlib.sha256()
    with path.open("rb") as handle:
        for chunk in iter(lambda: handle.read(1024 * 1024), b""):
            digest.update(chunk)
    return digest.hexdigest()


def build_manifest(version: str, notes: str, installer: Path, repo: str = REPO) -> dict:
    """The latest.json document for one built installer."""
    if not VERSION_RE.fullmatch(version):
        raise BuildError(f"invalid manifest version: {version!r}")
    if not installer.is_file():
        raise BuildError(f"installer not found: {installer}")
    name = installer.name
    tag = f"v{version}"
    base = f"https://github.com/{repo}/releases"
    return {
        "version": version,
        "notes": normalize_notes(notes),
        "page_url": f"{base}/tag/{tag}",
        "assets": {
            "windows-x64": {
                "name": name,
                "url": f"{base}/download/{tag}/{name}",
                "size": installer.stat().st_size,
                "sha256": _sha256(installer),
            }
        },
    }


def write_manifest(path: Path, manifest: dict) -> None:
    text = json.dumps(manifest, ensure_ascii=False, indent=2) + "\n"
    with path.open("w", encoding="utf-8", newline="\n") as handle:
        handle.write(text)


def _is_generated_artifact(entry: Path) -> bool:
    return (
        entry.is_file()
        and not entry.is_symlink()
        and (entry.name == MANIFEST_NAME or SETUP_RE.fullmatch(entry.name) is not None)
    )


def unexpected_entries(dist: Path) -> list[str]:
    """Names in dist/ that this build does not own."""
    if not dist.exists():
        return []
    if not dist.is_dir():
        return [dist.name]
    return sorted(entry.name for entry in dist.iterdir() if not _is_generated_artifact(entry))


def prepare_dist(dist: Path) -> None:
    """Create dist/ and drop earlier generated deliverables, never anything else."""
    stray = unexpected_entries(dist)
    if stray:
        raise BuildError(
            f"{dist} may only contain {MANIFEST_NAME} and {INSTALLER_FILE_HINT}; "
            f"move these away first: {', '.join(stray)}"
        )
    dist.mkdir(parents=True, exist_ok=True)
    for entry in dist.iterdir():
        entry.unlink()


def find_iscc(explicit: str | None = None) -> Path:
    if explicit:
        candidate = Path(explicit).expanduser()
        if candidate.is_file():
            return candidate
        raise BuildError(f"ISCC not found at --iscc path: {candidate}")

    candidates: list[Path | None] = []
    env_iscc = os.environ.get("ISCC")
    if env_iscc:
        candidates.append(Path(env_iscc))
    which = shutil.which("ISCC") or shutil.which("iscc")
    if which:
        candidates.append(Path(which))
    candidates.append(Path.home() / "InnoSetup6" / "ISCC.exe")
    for env_name, parts in (
        ("LOCALAPPDATA", ("Programs", "Inno Setup 6", "ISCC.exe")),
        ("ProgramFiles(x86)", ("Inno Setup 6", "ISCC.exe")),
        ("ProgramFiles", ("Inno Setup 6", "ISCC.exe")),
    ):
        base = os.environ.get(env_name)
        if base:
            candidates.append(Path(base).joinpath(*parts))
    for candidate in candidates:
        if candidate is not None and candidate.is_file():
            return candidate
    raise BuildError("Inno Setup compiler (ISCC.exe) not found; pass --iscc PATH or set ISCC")


def build_env() -> dict[str, str]:
    env = os.environ.copy()
    # NativeAOT's linker lookup goes through vswhere; make sure it is on PATH
    # even when the VS Installer directory is not inherited by this shell.
    vs_installer = (
        Path(os.environ.get("ProgramFiles(x86)", r"C:\Program Files (x86)"))
        / "Microsoft Visual Studio"
        / "Installer"
    )
    if vs_installer.is_dir():
        path = env.get("PATH", "")
        if str(vs_installer).lower() not in path.lower():
            env["PATH"] = str(vs_installer) + os.pathsep + path
    return env


def _run(command: list[str], env: dict[str, str] | None = None) -> None:
    print("+ " + subprocess.list2cmdline(command), flush=True)
    try:
        subprocess.run(command, cwd=str(ROOT), env=env, check=True)
    except FileNotFoundError as exc:
        raise BuildError(f"command not found: {command[0]}") from exc
    except subprocess.CalledProcessError as exc:
        raise BuildError(f"command failed with exit code {exc.returncode}: {command[0]}") from exc


def _notes_from_args(notes: str | None, notes_file: str | None) -> str:
    if notes_file:
        try:
            return normalize_notes(Path(notes_file).read_text(encoding="utf-8-sig"))
        except OSError as exc:
            raise BuildError(f"cannot read notes file {notes_file}: {exc}") from exc
    return normalize_notes(notes or "")


def build(notes: str = "", *, skip_publish: bool = False, iscc_path: str | None = None) -> dict:
    version = read_version()
    if not ISS.is_file():
        raise BuildError(f"Inno Setup source is missing: {ISS} (tracked in git; run git restore)")
    iscc = find_iscc(iscc_path)
    app_exe = PUBLISH_DIR / APP_EXE
    expected = DIST / setup_file_name(version)

    stray = unexpected_entries(DIST)
    if stray:
        raise BuildError(
            f"{DIST} may only contain {MANIFEST_NAME} and {INSTALLER_FILE_HINT}; "
            f"move these away first: {', '.join(stray)}"
        )
    if skip_publish:
        if not app_exe.is_file():
            raise BuildError(f"--skip-publish: publish output not found: {app_exe}")
    else:
        env = build_env()
        if shutil.which("dotnet", path=env.get("PATH")) is None:
            raise BuildError("dotnet SDK not found on PATH")
        _run(
            [
                "dotnet",
                "publish",
                str(CSPROJ),
                "-c",
                "Release",
                "-r",
                "win-x64",
                "--nologo",
            ],
            env,
        )
    if not app_exe.is_file():
        raise BuildError(f"publish finished but {app_exe} is missing")
    print(f"publish intermediate: {app_exe} ({app_exe.stat().st_size:,} bytes)", flush=True)

    prepare_dist(DIST)
    _run([str(iscc), str(ISS)])
    if not expected.is_file():
        present = sorted(p.name for p in DIST.iterdir()) if DIST.is_dir() else []
        raise BuildError(f"ISCC finished but {expected} is missing; dist contains: {present}")

    manifest = build_manifest(version, notes, expected)
    write_manifest(DIST / MANIFEST_NAME, manifest)

    present = sorted(p.name for p in DIST.iterdir())
    wanted = sorted([expected.name, MANIFEST_NAME])
    if present != wanted:
        raise BuildError(f"dist contains unexpected deliverables: {present}; expected {wanted}")
    asset = manifest["assets"]["windows-x64"]
    print(f"dist/{expected.name}  {asset['size']:,} bytes  sha256={asset['sha256']}")
    print(f"dist/{MANIFEST_NAME}  version {version}")
    return manifest


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(
        description=(__doc__ or "").split("\n\n", 1)[0],
        formatter_class=argparse.RawDescriptionHelpFormatter,
    )
    group = parser.add_mutually_exclusive_group()
    group.add_argument("--notes", help="release notes text for dist/latest.json")
    group.add_argument("--notes-file", help="UTF-8 file with release notes for dist/latest.json")
    parser.add_argument(
        "--skip-publish",
        action="store_true",
        help="reuse native/WallpaperChanger/bin/Release/.../publish instead of running dotnet publish",
    )
    parser.add_argument("--iscc", help="path to Inno Setup ISCC.exe (default: ISCC, PATH, common install dirs)")
    args = parser.parse_args(argv)
    try:
        notes = _notes_from_args(args.notes, args.notes_file)
        build(notes, skip_publish=args.skip_publish, iscc_path=args.iscc)
    except BuildError as exc:
        print(f"build_dist: error: {exc}", file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main())
