"""Bundle the local playback fixtures. Requires Python 3.10+, ffmpeg and ffprobe."""
from __future__ import annotations

import argparse
import hashlib
import json
from pathlib import Path
import shutil
import subprocess
from tempfile import TemporaryDirectory
from uuid import uuid4
import xml.etree.ElementTree as ET
from zipfile import ZipFile, ZIP_DEFLATED

ROOT = Path(__file__).resolve().parents[1]
SAMPLE = "01 章节与双字幕"
SECTIONS = ((0, 6, "片头"), (6, 20, "正片"), (20, 26, "片尾"), (26, 32, "彩蛋"))
CAPTIONS = (
    (0, 6, "片头 · 按 Enter 跳到正片", "Opening · Press Enter to skip"),
    (6, 12, "正片 · 按空格暂停或继续", "Main feature · Press Space to pause or resume"),
    (12, 16, "可在字幕面板选择第二字幕", "Select a second track in the subtitles panel"),
    (16, 20, "按 C 查看四个章节", "Press C for the chapter list"),
    (20, 26, "片尾 · 按 Enter 跳至彩蛋", "Closing credits · Press Enter for the extra scene"),
    (26, 32, "彩蛋 · 跳过片尾后仍保留这一段", "Extra scene · The last chapter was preserved"),
)


def probe(binary: str, path: Path) -> dict:
    data = subprocess.check_output([
        binary, "-v", "error", "-protocol_whitelist", "file", "-f", "matroska",
        "-count_packets", "-show_chapters", "-show_entries",
        "stream=codec_type,codec_name,width,height,pix_fmt,color_transfer,color_primaries,"
        "avg_frame_rate,nb_read_packets:format=duration:chapter=start_time,end_time:chapter_tags=title",
        "-of", "json", str(path),
    ], timeout=30)
    return json.loads(data)


def validate_video(report: dict, expected: tuple, seconds: int) -> None:
    video, = (track for track in report["streams"] if track["codec_type"] == "video")
    actual = (video["width"], video["height"], video["avg_frame_rate"],
              video["color_transfer"], int(video["nb_read_packets"]))
    if (actual != expected or video["codec_name"] != "hevc" or
            video["pix_fmt"] != "yuv420p10le" or video["color_primaries"] != "bt2020" or
            abs(float(report["format"]["duration"]) - seconds) > .06):
        raise ValueError(f"Unexpected fixture {actual} (expected {expected}).")


def chapter_demo(ffmpeg: str, ffprobe: str, stage: Path) -> list[Path]:
    meta = stage / "chapters.txt"
    meta.write_text(";FFMETADATA1\n" + "".join(
        f"[CHAPTER]\nTIMEBASE=1/1000\nSTART={start * 1000}\nEND={end * 1000}\ntitle={name}\n"
        for start, end, name in SECTIONS), encoding="utf-8")
    for index, name in ((2, "zh"), (3, "en")):
        (stage / f"{name}.srt").write_text("".join(
            f"{number}\n00:00:{start:02},000 --> 00:00:{end-1:02},950\n{row[index]}\n\n"
            for number, row in enumerate(CAPTIONS, 1) for start, end in [row[:2]]
        ), encoding="utf-8")

    demo = stage / f"{SAMPLE}.mkv"
    # Preserve the original chart's PQ pixels and mastering metadata. Both tracks
    # contain digital silence. The captions and chapter names are local text.
    subprocess.run([
        ffmpeg, "-nostdin", "-v", "error", "-n", "-protocol_whitelist", "file",
        "-stream_loop", "1", "-i", str(ROOT / "src/LovisPlayer.Desktop/Assets/HDR10.mp4"),
        "-f", "lavfi", "-i", "anullsrc=sample_rate=48000:channel_layout=stereo:d=32",
        "-f", "srt", "-i", "zh.srt", "-f", "srt", "-i", "en.srt",
        "-f", "ffmetadata", "-i", meta.name,
        "-map", "0:v:0", "-map", "1:a:0", "-map", "1:a:0", "-map", "2:s:0", "-map", "3:s:0",
        "-map_chapters", "4", "-map_metadata", "4", "-c:v", "copy", "-c:a", "aac", "-c:s", "srt",
        "-metadata:s:a:0", "language=zho", "-metadata:s:a:0", "title=静音轨 A",
        "-metadata:s:a:1", "language=eng", "-metadata:s:a:1", "title=Silent track B",
        "-metadata:s:s:0", "language=zho", "-metadata:s:s:0", "title=简体中文",
        "-metadata:s:s:1", "language=eng", "-metadata:s:s:1", "title=English",
        "-disposition:s:0", "default", "-disposition:s:1", "0", demo.name,
    ], cwd=stage, timeout=60, check=True)
    report = probe(ffprobe, demo)
    validate_video(report, (1920, 1080, "24/1", "smpte2084", 768), 32)
    chapters = [(round(float(c["start_time"])), round(float(c["end_time"])), c.get("tags", {}).get("title"))
                for c in report["chapters"]]
    if tuple(chapters) != SECTIONS or [t["codec_name"] for t in report["streams"]] != [
            "hevc", "aac", "aac", "subrip", "subrip"]:
        raise ValueError(f"Incorrect chapter or track layout. Chapters were {chapters!r}.")

    nfo = stage / f"{SAMPLE}.nfo"
    nfo.write_text("<movie><title>章节与双字幕</title><genre>演示</genre><plot>"
                   "32 秒静音样片。片头 6 秒，片尾结束后保留最后一章。含中英字幕与双音轨。"
                   "</plot></movie>\n", encoding="utf-8")
    return [demo, nfo]


def audio_demos(ffmpeg: str, ffprobe: str, stage: Path) -> list[Path]:
    """Preserve original video packets. Use only synthetic silence for codec checks."""
    result = []
    for name, encoder, codec, bitrate in (
        ("06 Dolby Digital", "ac3", "ac3", "192k"),
        ("07 Dolby Digital Plus", "eac3", "eac3", "192k"),
        ("08 DTS", "dca", "dts", "1411200"),
    ):
        target = stage / f"{name}.mkv"
        options = ["-strict:a", "experimental"] if encoder == "dca" else []
        subprocess.run([
            ffmpeg, "-nostdin", "-v", "error", "-n", "-protocol_whitelist", "file",
            "-i", str(ROOT / "src/LovisPlayer.Desktop/Assets/HDR10.mp4"),
            "-f", "lavfi", "-i", "anullsrc=sample_rate=48000:channel_layout=stereo:d=16",
            "-map", "0:v:0", "-map", "1:a:0", "-c:v", "copy", "-c:a", encoder,
            *options, "-b:a", bitrate, target.name,
        ], cwd=stage, timeout=45, check=True)
        report = probe(ffprobe, target)
        validate_video(report, (1920, 1080, "24/1", "smpte2084", 384), 16)
        if [stream["codec_name"] for stream in report["streams"]] != ["hevc", codec]:
            raise ValueError(f"Incorrect codec for {name}.")
        result.append(target)
    return result


def main() -> None:
    cli = argparse.ArgumentParser(description=__doc__)
    cli.add_argument("fixtures", type=Path, help="A trusted directory from Test-Playback.ps1 -Uhd -FixturesOnly")
    cli.add_argument("--audio", action="store_true", help="Include silent AC-3, E-AC-3 and DTS test clips (requires dca)")
    cli.add_argument("--ffmpeg", default="ffmpeg.exe")
    cli.add_argument("--ffprobe", default="ffprobe.exe")
    args = cli.parse_args()
    version = ET.parse(ROOT / "Directory.Build.props").findtext("./PropertyGroup/Version")
    if not version or len(version.split(".")) != 3 or not all(x.isdecimal() for x in version.split(".")):
        raise ValueError("Expected a three-part version.")
    dest = ROOT / "dist"
    dest.mkdir(exist_ok=True)
    output = dest / f"LovisPlayer-{version}-samples.zip"
    with TemporaryDirectory(prefix="fixture-", dir=dest) as temp:
        stage = Path(temp)
        media = {x.name: x for x in chapter_demo(args.ffmpeg, args.ffprobe, stage)}
        for src, name, expected in (
            ("synthetic-pq.mkv", "02 4K60 PQ.mkv", (3840, 2160, "60/1", "smpte2084", 360)),
            ("synthetic-hlg.mkv", "03 HLG.mkv", (1280, 720, "30/1", "arib-std-b67", 180)),
        ):
            path = args.fixtures / src
            info = probe(args.ffprobe, path)
            validate_video(info, expected, 6)
            if len(info["streams"]) != 1:
                raise ValueError("Expected a silent stand-alone video.")
            media[name] = path
        for src, name in (("bluray.iso", "04 Blu-ray.iso"), ("dvd.iso", "05 DVD.iso")):
            path = args.fixtures / src
            if not path.exists():
                print(f"Optional disc fixture missing, skipping {src}")
                continue
            if not 2048 < path.stat().st_size < 16 * 1024 * 1024:
                raise ValueError(f"Unexpected size for {src}")
            media[name] = path
        if args.audio:
            for path in audio_demos(args.ffmpeg, args.ffprobe, stage):
                media[path.name] = path
        tracks = [name for name in media if name.endswith((".mkv", ".iso"))]
        listing = stage / "连续播放.m3u"
        listing.write_text("#EXTM3U\n" + "\n".join(tracks) + "\n", encoding="utf-8")
        media[listing.name] = listing
        media["使用说明.md"] = ROOT / "docs" / "Samples.md"
        archive = stage / output.name
        with ZipFile(archive, "w", compression=ZIP_DEFLATED, compresslevel=6) as bundle:
            for name, path in media.items():
                if not path.is_file() or path.is_symlink():
                    raise ValueError("Expected a regular file.")
                bundle.write(path, f"LovisPlayer 样片/{name}")
        with ZipFile(archive) as bundle:
            if bundle.testzip() is not None:
                raise ValueError("Sample ZIP verification failed.")
        digest = hashlib.sha256()
        with archive.open("rb") as stream:
            while data := stream.read(1024 * 1024):
                digest.update(data)
        sha = digest.hexdigest()
        # On Windows a TemporaryDirectory may carry an owner-only ACL. Stage the
        # final file with the distribution folder's ordinary inherited permissions.
        pending = dest / f".{output.name}.{uuid4().hex}.tmp"
        target = pending.open("xb")
        try:
            with target, archive.open("rb") as source:
                shutil.copyfileobj(source, target)
            pending.replace(output)
        finally:
            pending.unlink(missing_ok=True)
        output.with_suffix(".zip.sha256").write_text(f"{sha}  {output.name}\n", encoding="ascii")
        print(f"Sample kit: {len(media)} files, {output.stat().st_size} bytes")
        print(f"SHA-256: {sha}")


if __name__ == "__main__":
    main()
