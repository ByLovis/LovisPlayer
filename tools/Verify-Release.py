"""Check local release archives in place, without extracting or executing their contents."""
from __future__ import annotations

import argparse
import hashlib
from pathlib import Path, PurePosixPath
import posixpath
import re
from urllib.parse import unquote, urlsplit
import xml.etree.ElementTree as ET
from zipfile import BadZipFile, ZipFile, ZipInfo

ROOT = Path(__file__).resolve().parents[1]
VAD = "src/LovisPlayer.Desktop/Assets/ggml-silero-v6.2.0.bin"
CAPTION_LIBRARIES = {
    f"runtimes/{backend}win-x64/{library}.dll"
    for backend in ("", "vulkan/")
    for library in ("whisper", "ggml-whisper", "ggml-cpu-whisper", "ggml-base-whisper")
} | {"runtimes/vulkan/win-x64/ggml-vulkan-whisper.dll"}
COMMON = {"README.md", "LICENSE", "PRIVACY.md", "TERMS.md", "THIRD-PARTY-NOTICES.md", "docs/Glass.md", "docs/Verification.md",
          "docs/LiveCaptions.md", "licenses/whisper-net-license.txt", "licenses/whisper-license.txt",
          "licenses/openai-license.txt", "licenses/silero-license.txt", "licenses/microsoft-extensions-license.txt",
          "licenses/VulkanRT-License.txt", "licenses/Vulkan-Loader-LICENSE.txt",
          "licenses/libmpv-REVISIONS.txt", "licenses/libmpv-NOTICES.txt",
          "licenses/mpv-Copyright.txt", "licenses/Inno-Setup-LICENSE.txt", "licenses/FFmpeg-COPYING.GPLv3.txt"}
REQUIRED = {
    "win-x64": COMMON | CAPTION_LIBRARIES | {"LovisPlayer.exe", "libmpv-2.dll", "vulkan-1.dll",
                                             "Assets/HDR10.mp4", "Assets/VideoGlass.glsl", "wpfgfx_cor3.dll"},
    "source": COMMON | {"LovisPlayer.slnx", "Directory.Build.props", "global.json", "tools/Build.ps1",
                        ".gitattributes", ".gitignore", ".github/workflows/check.yml", "tools/Bootstrap.ps1",
                        "CHANGELOG.md", "CONTRIBUTING.md", "SECURITY.md", "installer/LovisPlayer.iss",
                        "tools/Compile-Installer.ps1", "tools/Get-InnoSetup.ps1", "tools/Release.ps1",
                        "tools/Pack-Source.ps1", "tools/Verify-Release.py", "docs/Building.md",
                        VAD, "src/LovisPlayer.Desktop/Services/CaptionWorker.cs",
                        "src/LovisPlayer.Desktop/Player/LiveCaptions.cs", "src/LovisPlayer.Playback/CaptionAudio.cs",
                        "src/LovisPlayer.Core/Subtitles/SubtitleTranslator.cs", "src/LovisPlayer.Desktop/Player/SubtitleTranslation.cs",
                        "src/LovisPlayer.Core/PikPak/PikPakOAuth.cs", "src/LovisPlayer.Desktop/Pages/PikPak.cs",
                        "tests/LovisPlayer.UiTests/CaptionChecks.cs", "tests/LovisPlayer.UiTests/SubtitleTranslationTests.cs",
                        "tests/LovisPlayer.UiTests/PikPakTests.cs", "tests/LovisPlayer.Tests/PikPakFixture.cs",
                        "src/LovisPlayer.Desktop/Assets/VideoGlass.glsl",
                        "src/LovisPlayer.Desktop/Optics/Lens.hlsl", "src/LovisPlayer.Desktop/Optics/Lens.ps",
                        "tests/LovisPlayer.UiTests/Fixtures/Observatory.png"},
    "samples": {"01 章节与双字幕.mkv", "01 章节与双字幕.nfo", "连续播放.m3u", "使用说明.md"},
}
EXCLUDED = {".git", ".artifacts", ".worktrees", "obj", "bin", "testresults", "__pycache__"}


def file_hash(file: Path) -> str:
    digest = hashlib.sha256()
    with file.open("rb") as stream:
        for block in iter(lambda: stream.read(1024 * 1024), b""):
            digest.update(block)
    return digest.hexdigest()


def entries(bundle: ZipFile, kind: str) -> dict[str, ZipInfo]:
    root = "LovisPlayer 样片" if kind == "samples" else "LovisPlayer"
    paths = set()
    files = {}
    for item in bundle.infolist():
        name = item.filename.replace("\\", "/").removesuffix("/")
        parts = name.split("/")
        if (parts[0] != root or any(p in ("", ".", "..") or ":" in p or p.endswith((" ", ".")) for p in parts)
                or name.casefold() in paths or (item.external_attr >> 16) & 0o170000 == 0o120000):
            raise ValueError(f"Invalid or duplicate path: {name}")
        paths.add(name.casefold())
        if item.is_dir():
            continue
        relative = "/".join(parts[1:])
        if not relative or item.file_size == 0 or EXCLUDED.intersection(p.casefold() for p in parts):
            raise ValueError(f"Unexpected or empty entry: {name}")
        suffix = PurePosixPath(relative).suffix.casefold()
        if (any(p.casefold().startswith((".env", "profile.bin")) for p in parts)
                or suffix in {".dmp", ".log", ".pfx", ".p12", ".key", ".pem", ".snk"}
                or relative.casefold().endswith(".local.json")):
            raise ValueError(f"Private file in package: {relative}")
        if suffix == ".bin" and not (kind == "source" and relative == VAD):
            raise ValueError(f"Unexpected model or local data: {relative}")
        if kind == "source" and (suffix in {".dll", ".exe", ".pdb"} or "_wpftmp." in relative):
            raise ValueError(f"Build output in source: {relative}")
        if kind == "win-x64" and (parts[1].casefold() in {"tests", "src", "tools"} or suffix in {".pdb", ".cs"}):
            raise ValueError(f"Development file in application: {relative}")
        files[relative] = item
    missing = REQUIRED[kind].difference(files)
    if missing:
        raise ValueError(f"Missing files: {sorted(missing)}")
    return files


def check_links(bundle: ZipFile, files: dict[str, ZipInfo]) -> None:
    # Include implicit directories linked from the project overview.
    targets = set(files)
    for name in files:
        targets.update(str(parent) for parent in PurePosixPath(name).parents)
    for name, entry in files.items():
        if not name.endswith(".md") or name.startswith("licenses/"):
            continue
        body = bundle.read(entry).decode("utf-8-sig")
        for href in re.findall(r"\]\(([^)]+)\)", body):
            url = urlsplit(href.strip("<>"))
            if url.scheme or url.netloc or not url.path:
                continue
            path = posixpath.normpath(posixpath.join(posixpath.dirname(name), unquote(url.path)))
            if path not in targets:
                raise ValueError(f"Broken link in {name}: {href}")


def verify_hash(archive: Path) -> str:
    manifest = Path(str(archive) + ".sha256")
    if not manifest.exists():
        manifest = archive.parent / "SHA256SUMS.txt"
    matches = [line.split(maxsplit=1) for line in manifest.read_text("ascii").splitlines()
               if line.endswith("  " + archive.name)]
    if len(matches) != 1:
        raise ValueError(f"Missing or duplicate digest: {archive.name}")
    expected = matches[0]
    if expected != [file_hash(archive), archive.name]:
        raise ValueError(f"Digest or file name mismatch: {archive.name}")
    return expected[0]


def verify(folder: Path, version: str, kind: str, installed: Path | None = None) -> None:
    archive = folder / f"LovisPlayer-{version}-{kind}.zip"
    digest = verify_hash(archive)
    with ZipFile(archive) as bundle:
        files = entries(bundle, kind)
        broken = bundle.testzip()
        if broken:
            raise BadZipFile(f"Corrupt entry: {broken}")
        check_links(bundle, files)
        if kind != "samples":
            build = (ROOT / "tools/Build.ps1").read_text("utf-8-sig")
            for path in ("LICENSE", "PRIVACY.md", "TERMS.md", "THIRD-PARTY-NOTICES.md", *(
                    p.relative_to(ROOT).as_posix() for p in (ROOT / "licenses").rglob("*") if p.is_file())):
                if path not in files or bundle.read(files[path]) != (ROOT / path).read_bytes():
                    raise ValueError(f"Missing or stale notice: {path}")
        if kind == "win-x64":
            bootstrap = (ROOT / "tools/Bootstrap.ps1").read_text("utf-8-sig")
            for filename, variable in (("libmpv-2.dll", "dllHash"), ("vulkan-1.dll", "loaderHash")):
                pin = re.search(r"(?m)^\$" + variable + r" = '([a-fA-F0-9]{64})'", bootstrap)
                if not pin or hashlib.sha256(bundle.read(files[filename])).hexdigest() != pin[1].lower():
                    raise ValueError(f"Bundled {filename} differs from the pinned DLL.")
            pins = dict(re.findall(r"(?m)^\s*'(runtimes/[^']+\.dll)' = '([a-f0-9]{64})'", build))
            if set(pins) != CAPTION_LIBRARIES:
                raise ValueError("Missing or unexpected caption runtime pins in tools/Build.ps1.")
            for filename, expected in pins.items():
                if hashlib.sha256(bundle.read(files[filename])).hexdigest() != expected:
                    raise ValueError(f"Unexpected caption runtime: {filename}")
            if installed is not None:
                for path, item in files.items():
                    if file_hash(installed / path) != hashlib.sha256(bundle.read(item)).hexdigest():
                        raise ValueError(f"Installed file differs from ZIP: {path}")
                print(f"PASS  Installed files identical to ZIP ({len(files)} files)")
        if kind == "source":
            pin = re.search(r"(?m)^\$vadHash = '([a-f0-9]{64})'", build)
            if not pin or hashlib.sha256(bundle.read(files[VAD])).hexdigest() != pin[1]:
                raise ValueError("Embedded Silero VAD model differs from its pinned version.")
            project = ET.fromstring(bundle.read(files["Directory.Build.props"]))
            if project.findtext("PropertyGroup/Version") != version:
                raise ValueError("Source version does not match the archive name.")
        if kind == "samples":
            playlist = bundle.read(files["连续播放.m3u"]).decode("utf-8-sig")
            tracks = [line for line in playlist.splitlines() if line and not line.startswith("#")]
            if tracks != sorted(name for name in files if name.endswith((".mkv", ".iso"))):
                raise ValueError("Sample playlist and bundled media differ.")
    print(f"PASS  {archive.name}  {len(files)} files  {digest}")


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--samples", action="store_true", help="Also check the optional sample archive.")
    parser.add_argument("--installer", action="store_true", help="Check the setup program's digest.")
    parser.add_argument("--core-source", action="store_true", help="Verify the matching libmpv source archive.")
    parser.add_argument("--installed", type=Path, help="Compare the installed files with the verified ZIP.")
    parser.add_argument("--folder", type=Path, default=ROOT / "dist")
    options = parser.parse_args()
    version = ET.parse(ROOT / "Directory.Build.props").findtext("PropertyGroup/Version")
    if not version or not re.fullmatch(r"\d+\.\d+\.\d+", version):
        parser.error("Expected a three-part project version.")
    try:
        for kind in REQUIRED:
            if kind != "samples" or options.samples:
                verify(options.folder, version, kind, options.installed)
        if options.installer:
            setup = options.folder / f"LovisPlayer-{version}-Setup-x64.exe"
            digest = verify_hash(setup)
            with setup.open("rb") as stream:
                if stream.read(2) != b"MZ":
                    raise ValueError(f"Invalid installer: {setup.name}")
            print(f"PASS  {setup.name}  {digest}")
        if options.core_source:
            release = (ROOT / "tools/Release.ps1").read_text("utf-8-sig")
            name = re.search(r"(?m)^\$coreName = '(libmpv-source-[0-9]{8}\.tar\.xz)'", release)
            pin = re.search(r"(?m)^\$coreHash = '([a-fA-F0-9]{64})'", release)
            if not name or not pin or verify_hash(options.folder / name[1]) != pin[1].lower():
                raise ValueError("Missing or incorrect native source archive.")
            print(f"PASS  {name[1]}  {pin[1]}")
    except (BadZipFile, OSError, ValueError, ET.ParseError) as exc:
        parser.exit(1, f"FAIL  {exc}\n")


if __name__ == "__main__":
    main()
