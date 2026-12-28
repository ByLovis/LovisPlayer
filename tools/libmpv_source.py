"""Plan the single shared libmpv source asset and verify release references."""
from __future__ import annotations

import argparse
import hashlib
import json
from pathlib import Path
import re
from urllib.error import HTTPError
from urllib.request import Request, urlopen
import xml.etree.ElementTree as ET

ROOT = Path(__file__).resolve().parents[1]
REPOSITORY = "ByLovis/LovisPlayer"
# Pin the release hosting this build's source, independent of the app version.
SOURCE_TAG = "v0.5.10"
ARCHIVE = "libmpv-source-20261204.tar.xz"
SHA256 = "9822f7d95a0932607ec54bd05166b1d8519742c3e1699c7ef713cfd826f27ebc"
URL = f"https://github.com/{REPOSITORY}/releases/download/{SOURCE_TAG}/{ARCHIVE}"
UPSTREAM = f"https://github.com/getmydia/media_kit_hdr/releases/download/{ARCHIVE.removesuffix('.tar.xz')}/{ARCHIVE}"
REFERENCE = [f"# libmpv source: {URL}", f"# SHA-256: {SHA256}"]


def check_pins() -> None:
    bootstrap = (ROOT / "tools/Bootstrap.ps1").read_text("utf-8-sig")
    notice = (ROOT / "THIRD-PARTY-NOTICES.md").read_text("utf-8-sig")
    dll = re.search(r"(?m)^\$dllHash = '([a-fA-F0-9]{64})'", bootstrap)
    build = re.fullmatch(r"libmpv-source-([0-9]{8})\.tar\.xz", ARCHIVE)
    if (not build or not re.fullmatch(r"v\d+\.\d+\.\d+", SOURCE_TAG)
            or not re.fullmatch(r"[a-f0-9]{64}", SHA256)
            or not re.search(rf"(?m)^\$mpvUrl = '[^']*/mpv-dev-x86_64-{build[1]}-", bootstrap)
            or not dll or f"| `libmpv-2.dll` | `{dll[1].lower()}` |" not in notice
            or f"]({URL})" not in notice or f"| `{ARCHIVE}` | `{SHA256}` |" not in notice):
        raise ValueError("Align the libmpv build, source pins and THIRD-PARTY-NOTICES.md.")


def fetch_release() -> dict | None:
    request = Request(f"https://api.github.com/repos/{REPOSITORY}/releases/tags/{SOURCE_TAG}",
                      headers={"User-Agent": "LovisPlayer-Release", "Accept": "application/vnd.github+json"})
    try:
        with urlopen(request, timeout=30) as response:
            release = json.load(response)
            if not isinstance(release, dict) or not isinstance(release.get("assets"), list):
                raise ValueError("Invalid GitHub release response.")
            return release
    except HTTPError as exc:
        if exc.code != 404:
            raise
        return None


def needs_upload(version: str, offline: bool) -> bool:
    if offline:
        return False
    release = fetch_release()
    if release is None:
        if SOURCE_TAG == f"v{version}":
            return True
        raise ValueError(f"Missing shared release {SOURCE_TAG}. Restore the source at {URL}.")
    assets = [asset for asset in release["assets"] if isinstance(asset, dict) and asset.get("name") == ARCHIVE]
    if (release.get("tag_name") != SOURCE_TAG or release.get("draft") is not False or len(assets) != 1
            or assets[0].get("state") != "uploaded" or assets[0].get("browser_download_url") != URL
            or assets[0].get("digest") != f"sha256:{SHA256}"):
        raise ValueError(f"Missing or mismatched shared source at {URL}. Check the release before continuing.")
    return False


def file_hash(file: Path) -> str:
    digest = hashlib.sha256()
    with file.open("rb") as stream:
        for block in iter(lambda: stream.read(1024 * 1024), b""):
            digest.update(block)
    return digest.hexdigest()


def verify_source(folder: Path, version: str) -> None:
    lines = (folder / "SHA256SUMS.txt").read_text("ascii").splitlines()
    sources = list(folder.glob("libmpv-source-*.tar.xz"))
    entries = [line for line in lines if "libmpv-source-" in line or line.startswith("# SHA-256:")]
    if sources:
        if (SOURCE_TAG != f"v{version}" or sources != [folder / ARCHIVE]
                or entries != [f"{SHA256}  {ARCHIVE}"] or file_hash(sources[0]) != SHA256):
            raise ValueError("Unexpected or incorrect bundled libmpv source.")
    elif entries != REFERENCE:
        raise ValueError("Missing or incorrect shared libmpv source reference.")


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    modes = parser.add_mutually_exclusive_group(required=True)
    modes.add_argument("--check-remote", action="store_true", help="Require a published source with the pinned digest.")
    modes.add_argument("--plan", action="store_true", help="Print a JSON plan for Release.ps1.")
    parser.add_argument("--offline", action="store_true", help="Prepare a reference without contacting GitHub.")
    options = parser.parse_args()
    if options.check_remote and options.offline:
        parser.error("--check-remote requires network access.")
    try:
        check_pins()
        version = ET.parse(ROOT / "Directory.Build.props").findtext("PropertyGroup/Version")
        upload = needs_upload(version, options.offline)
        if options.check_remote:
            if upload:
                raise ValueError(f"Source has not yet been published at {URL}.")
            print(f"PASS  {URL}  {SHA256}")
        else:
            notes = f"[libmpv 源码、补丁和构建脚本]({URL}) · SHA-256 `{SHA256}`"
            print(json.dumps(dict(upload=upload, name=ARCHIVE, sha256=SHA256, url=URL,
                                  upstream=UPSTREAM, reference=REFERENCE, notes=notes)))
    except (OSError, ValueError, ET.ParseError) as exc:
        parser.exit(1, f"FAIL  {exc}\n")


if __name__ == "__main__":
    main()
