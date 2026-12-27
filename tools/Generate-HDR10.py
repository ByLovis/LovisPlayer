"""Author and inspect LovisPlayer's silent HDR10 signal check.

Requires Python 3.11+, numpy, Pillow, Windows fonts, ffmpeg with 10-bit libx265,
and ffprobe. The final video is replaced only after verification succeeds.
See docs/HDR10.md for the color equations, test points and operating limits.
"""

from __future__ import annotations

import argparse
from fractions import Fraction
from functools import cached_property, lru_cache
import hashlib
import json
import math
import os
from pathlib import Path
import shutil
import subprocess
import tempfile
import uuid

import numpy as np
from PIL import Image, ImageDraw, ImageFont

ROOT = Path(__file__).resolve().parents[1]
DEST = ROOT / "src/LovisPlayer.Desktop/Assets/HDR10.mp4"
WORK = ROOT / ".artifacts/timeline-tests"
FONTS = Path(os.environ.get("WINDIR", "C:/Windows")) / "Fonts"
W, H, FPS, SECONDS = 1920, 1080, 24, 16
FRAMES = FPS * SECONDS
X0, X1 = 120, 1800
PATCH_TOP, PATCH_BOTTOM = 278, 390
RAMP_TOP, RAMP_BOTTOM = 594, 666
STEPS = (0, 0.1, 1, 10, 50, 100, 203, 400, 600, 1000)
# Independent reference values for 10-bit narrow-range PQ. Do not derive in the verifier.
CODES = (64, 119, 195, 327, 450, 509, 573, 636, 674, 723)
CHANNELS = ((100, 0, 0), (0, 100, 0), (0, 0, 100),
            (0, 100, 100), (100, 0, 100), (100, 100, 0))
TRACK_LEFT, TRACK_RIGHT, TRACK_Y = 1056, 1780, 874
MASTER = "G(8500,39850)B(6550,2300)R(35400,14600)WP(15635,16450)L(10000000,1)"
MONO = "consola.ttf"
BODY = "msyh.ttc"
BOLD = "msyhbd.ttc"
LATIN = "seguisb.ttf"

# ITU-R BT.2100-3, tables 4, 6 and 9. All calculations preceding quantization
# use double precision. No 8-bit SDR picture is converted into HDR.
M1, M2 = 2610 / 16384, 2523 / 32
C1, C2, C3 = 3424 / 4096, 2413 / 128, 2392 / 128


def pq(nits):
    u = (np.asarray(nits, dtype=np.float64) / 10000) ** M1
    return ((C1 + C2 * u) / (1 + C3 * u)) ** M2


def nits(signal):
    q = np.clip(signal, 0, 1) ** (1 / M2)
    return 10000 * (np.maximum(q - C1, 0) / (C2 - C3 * q)) ** (1 / M1)


def grey(level):
    return int(np.rint(64 + 876 * pq(level)))


def yuv(rgb):
    r, g, b = pq(rgb)
    y = 0.2627 * r + 0.6780 * g + 0.0593 * b
    return np.rint([64 + 876 * y, 512 + 896 * (b - y) / 1.8814,
                    512 + 896 * (r - y) / 1.4746]).astype("<u2")


@lru_cache
def font(filename, size):
    return ImageFont.truetype(FONTS / filename, size)


class Pattern:
    def __init__(self):
        self.y = np.full((H, W), 64, dtype="<u2")
        self.u = np.full((H // 2, W // 2), 512, dtype="<u2")
        self.v = self.u.copy()
        self.layout()

    def rect(self, left, top, right, bottom, level):
        self.y[top:bottom, left:right] = grey(level)

    def caption(self, x, center_y, text, size, level, face=BODY, anchor="left"):
        # Rasterize glyph coverage separately. Text shades are authored in PQ.
        f = font(face, size)
        x0, y0, x1, y1 = f.getbbox(text)
        w, h = x1 - x0, y1 - y0
        mask = Image.new("L", (w, h))
        ImageDraw.Draw(mask).text((-x0, -y0), text, fill=255, font=f)
        left = x - {"left": 0, "right": w, "center": w // 2}[anchor]
        top = center_y - h // 2
        target = self.y[top:top+h, left:left+w]
        alpha = np.asarray(mask, dtype=np.float64) / 255
        target[:] = np.rint(target * (1 - alpha) + grey(level) * alpha)
        return left + w

    def logo(self):
        # Keep the original folded mark so app icon changes do not alter the HDR reference frames.
        mask = Image.new("L", (384, 384))
        points = [(6, 3), (4, 2), (2, 2), (1, 4), (1, 26), (2, 29), (4, 30),
                  (6, 29), (13, 25), (8, 22), (8, 11), (18, 16), (12, 19),
                  (18, 22.5), (28, 17), (29, 15), (27, 13)]
        ImageDraw.Draw(mask).polygon([(int(x*12), int(y*12)) for x, y in points], fill=255)
        alpha = np.asarray(mask.resize((48, 48), Image.Resampling.LANCZOS), dtype=np.float64) / 255
        a2 = alpha.reshape(24, 2, 24, 2).mean(axis=(1, 3))
        y, u, v = yuv((50, 110, 78))
        self.y[62:110, 120:168] = np.rint(64 + (int(y) - 64) * alpha)
        self.u[31:55, 60:84] = np.rint(512 + (int(u) - 512) * a2)
        self.v[31:55, 60:84] = np.rint(512 + (int(v) - 512) * a2)

    def layout(self):
        self.logo()
        self.caption(180, 88, "LovisPlayer", 32, 110, LATIN)
        self.caption(X1, 88, "HEVC MAIN 10    /    BT.2020    /    ST 2084    /    24 FPS", 24, 45, MONO, "right")
        self.rect(X0, 132, X1, 134, 2)
        after = self.caption(X0, 202, "HDR10", 58, 150, LATIN)
        self.caption(after + 22, 201, "显示测试", 48, 150, BOLD)
        self.caption(X1, 210, "标称亮度（nit）  /  10 位亮度码值（Y′）", 24, 45, BODY, "right")

        for i, level in enumerate(STEPS):
            x = X0 + 84 + 168 * i
            self.rect(x-70, PATCH_TOP-8, x+70, PATCH_BOTTOM+8, 0.55)
            self.rect(x-68, PATCH_TOP-6, x+68, PATCH_BOTTOM+6, 0)
            self.rect(x-62, PATCH_TOP, x+62, PATCH_BOTTOM, level)
            self.caption(x, 437, f"{level:g}", 34, 112, LATIN, "center")
            self.caption(x, 479, f"Y′ {grey(level):03d}", 22, 30, MONO, "center")

        self.caption(X0, 551, "PQ 连续渐变", 28, 110, BOLD)
        self.caption(X1, 553, "观察暗部层次和高光过渡", 23, 45, BODY, "right")
        self.y[RAMP_TOP:RAMP_BOTTOM, X0:X1] = np.rint(np.linspace(grey(0), grey(1000), X1-X0))
        for level in STEPS:
            x = X0 + round((X1-X0-1) * (grey(level)-64) / (grey(1000)-64))
            self.rect(x-1, RAMP_BOTTOM+6, x+1, RAMP_BOTTOM+20, 8)
            self.caption(x, RAMP_BOTTOM+50, f"{level:g}", 23, 42, MONO, "center")

        self.caption(X0, 804, "BT.2020 色条", 28, 110, BOLD)
        self.caption(888, 805, "100 nit   /   channel", 22, 45, MONO, "right")
        for i, rgb in enumerate(CHANNELS):
            left = X0 + 130 * i
            y, u, v = yuv(rgb)
            self.y[840:888, left:left+118] = y
            self.u[420:444, left//2:left//2+59] = u
            self.v[420:444, left//2:left//2+59] = v
            self.caption(left + 59, 914, "RGBCMY"[i], 22, 42, MONO, "center")

        self.caption(1036, 804, "运动检查", 28, 110, BOLD)
        self.caption(X1, 805, "203 nit   /   24 FPS", 22, 45, MONO, "right")
        self.rect(TRACK_LEFT, TRACK_Y-1, TRACK_RIGHT, TRACK_Y+1, 5)
        for x in np.linspace(TRACK_LEFT, TRACK_RIGHT, 9).round().astype(int):
            self.rect(x-1, TRACK_Y-7, x+1, TRACK_Y+7, 8)
        self.rect(X0, 952, X1, 954, 2)
        self.caption(X0, 996, "本片用于检查播放与显示效果，不能代替仪器校色。", 23, 36)
        self.caption(X1, 996, "1920 × 1080    /    16 s", 23, 36, MONO, "right")

    def motion(self, frame):
        # Move with zero speed at each turnaround and no discontinuity on repeat.
        k = 0.5 - 0.5 * math.cos(2 * math.pi * frame / FRAMES)
        x = TRACK_LEFT + (TRACK_RIGHT - TRACK_LEFT) * k
        left = math.floor(x) - 20
        patch = np.s_[TRACK_Y-20:TRACK_Y+20, left:left+40]
        yy, xx = np.ogrid[-20:20, -20:20]
        distance = np.hypot(xx + 0.5 - (x - math.floor(x)), yy + 0.5)
        alpha = np.clip(16.5 - distance, 0, 1)
        dot = np.rint(self.y[patch] * (1 - alpha) + grey(203) * alpha).astype("<u2")
        return patch, dot

    @cached_property
    def fall(self):
        # Quantized maxRGB over the static image, plus the moving disc's exact
        # change to the neutral portion of each frame. Round up to whole nits.
        # Most of the pattern is neutral. Reconstruct RGB only for the color swatches and logo.
        lut = nits((np.arange(1024)-64) / 876)
        light = lut[self.y]
        row, col = np.nonzero((self.u != 512) | (self.v != 512))
        cb = (self.u[row, col].astype(np.float64) - 512) / 896
        cr = (self.v[row, col].astype(np.float64) - 512) / 896
        for dy, dx in ((0, 0), (0, 1), (1, 0), (1, 1)):
            image = (2*row + dy, 2*col + dx)
            y = (self.y[image].astype(np.float64) - 64) / 876
            r, b = y + 1.4746 * cr, y + 1.8814 * cb
            g = (y - 0.2627 * r - 0.0593 * b) / 0.6780
            light[image] = nits(np.maximum(np.maximum(r, g), b))
        changes = []
        for i in range(FRAMES):
            patch, dot = self.motion(i)
            changes.append(lut[dot].sum() - light[patch].sum())
        return (light.sum() + max(changes)) / (W * H)


def encode(pattern, path):
    fall = pattern.fall
    print(f"Highest nominal frame average after quantization: {fall:.3f} nit")
    params = [
        "lossless=1", "hdr10=1", "colorprim=bt2020", "transfer=smpte2084",
        "colormatrix=bt2020nc", "range=limited", f"master-display={MASTER}",
        f"max-cll=1000,{math.ceil(fall)}", "keyint=96", "min-keyint=96",
        "scenecut=0", "open-gop=0", "pools=4", "frame-threads=2", "log-level=error", "info=0"
    ]
    cmd = [
        "ffmpeg", "-hide_banner", "-loglevel", "error", "-nostdin", "-y", "-f", "rawvideo",
        # Mark both ends, or FFmpeg can silently rematrix untagged YUV through RGB.
        "-pix_fmt", "yuv420p10le", "-s:v", f"{W}x{H}", "-r", str(FPS),
        "-color_range", "tv", "-color_primaries", "bt2020", "-colorspace", "bt2020nc",
        "-color_trc", "smpte2084", "-i", "pipe:0",
        "-an", "-c:v", "libx265", "-profile:v", "main10", "-preset", "fast", "-tag:v", "hvc1",
        "-color_range", "tv", "-color_primaries", "bt2020", "-colorspace", "bt2020nc",
        "-color_trc", "smpte2084", "-x265-params", ":".join(params),
        # x265 lossless defaults to unspecified level 255. Signal the level from the actual stream.
        "-bsf:v", "hevc_metadata=level=auto", "-movflags", "+faststart+write_colr",
        "-metadata", "title=LovisPlayer HDR10 Display Check", str(path)
    ]
    with subprocess.Popen(cmd, stdin=subprocess.PIPE) as proc:
        for i in range(FRAMES):
            frame = pattern.y.copy()
            patch, dot = pattern.motion(i)
            frame[patch] = dot
            for plane in (frame, pattern.u, pattern.v):
                proc.stdin.write(plane)
        proc.stdin.close()
        if proc.wait():
            raise RuntimeError("libx265 failed to encode the test pattern")


def require(condition, message):
    if not condition:
        raise ValueError(message)


def inspect_stream(path):
    probe = json.loads(subprocess.check_output([
        "ffprobe", "-v", "error", "-show_streams", "-show_frames",
        "-of", "json", str(path)
    ], encoding="utf-8"))
    require(len(probe["streams"]) == 1, "Expected only a video stream")
    stream = probe["streams"][0]
    for key, expected in {
        "codec_name": "hevc", "profile": "Main 10", "level": 120, "width": W, "height": H,
        "pix_fmt": "yuv420p10le", "color_range": "tv", "color_space": "bt2020nc",
        "color_transfer": "smpte2084", "color_primaries": "bt2020",
        "r_frame_rate": "24/1", "nb_frames": str(FRAMES)
    }.items():
        require(stream.get(key) == expected, f"{key} expected {expected}, found {stream.get(key)}")
    require(float(stream["duration"]) == SECONDS, "Incorrect duration")
    keyframes = [frame for frame in probe["frames"] if frame["key_frame"]]
    require([float(frame["pts_time"]) for frame in keyframes] == [0, 4, 8, 12], "Keyframe cadence changed")
    metadata = [
        {s["side_data_type"]: s for s in frame.get("side_data_list", [])}
        for frame in keyframes
    ]
    side = metadata[0]
    for kind in ("Mastering display metadata", "Content light level metadata"):
        require(kind in side and all(m.get(kind) == side[kind] for m in metadata),
                f"Inconsistent {kind} after seek")
    m = side["Mastering display metadata"]
    require(Fraction(m["max_luminance"]) == 1000 and Fraction(m["min_luminance"]) == Fraction(1, 10000),
            "Incorrect mastering luminance")
    for name, value in (("red", (35400, 14600)), ("green", (8500, 39850)),
                        ("blue", (6550, 2300)), ("white_point", (15635, 16450))):
        pair = tuple(Fraction(m[f"{name}_{axis}"]) for axis in "xy")
        require(pair == tuple(Fraction(n, 50000) for n in value), f"Incorrect {name} chromaticity")
    cll = side["Content light level metadata"]
    require(int(cll["max_content"]) == 1000, "Incorrect MaxCLL")
    require(0 < int(cll["max_average"]) <= 40, "Unexpected MaxFALL")
    require(path.stat().st_size <= 4_000_000, "File exceeds 4 MB")
    print(f"HEVC Main 10, BT.2020 / PQ / TV, {FRAMES} silent frames, {path.stat().st_size:,} bytes")
    print(f"MaxCLL {cll['max_content']} nit, MaxFALL {cll['max_average']} nit")
    return int(cll["max_average"])


def verify(path, original=None, d3d11=False):
    average = inspect_stream(path)
    if original is not None:
        require(average == math.ceil(original.fall), "Incorrect MaxFALL")
    digest = hashlib.sha256()
    size = W * H
    cmd = ["ffmpeg", "-v", "error", "-nostdin", "-i", str(path), "-map", "0:v:0", "-pix_fmt",
           "yuv420p10le", "-f", "rawvideo", "pipe:1"]
    with subprocess.Popen(cmd, stdout=subprocess.PIPE) as proc:
        try:
            for i in range(FRAMES):
                data = proc.stdout.read(3 * size)
                require(len(data) == 3 * size, f"Incomplete frame {i}")
                if d3d11:
                    digest.update(data)
                raw = np.frombuffer(data, dtype="<u2")
                y = raw[:size].reshape(H, W)
                u, v = raw[size:].reshape(2, H//2, W//2)
                samples = y[334, X0+84:X1:168]
                require(np.array_equal(samples, CODES), f"Grey step mismatch at frame {i}: {samples}")
                require(np.all(u[167, 102:900:84] == 512) and np.all(v[167, 102:900:84] == 512),
                        f"Non-neutral patches in frame {i}")
                ramp = y[630, X0:X1].astype(int)
                require(ramp[0] == 64 and ramp[-1] == 723 and np.all(np.isin(np.diff(ramp), [0, 1])),
                        f"Non-contiguous ramp in frame {i}")
                for j, rgb in enumerate(CHANNELS):
                    x = X0 + 130*j + 58
                    require(np.array_equal([y[874, x], u[437, x//2], v[437, x//2]], yuv(rgb)),
                            f"Color bar mismatch in frame {i}")
                moving = np.flatnonzero(y[TRACK_Y, 1000:] == 573) + 1000
                expected_x = TRACK_LEFT + (TRACK_RIGHT-TRACK_LEFT) * (1-math.cos(2*math.pi*i/FRAMES))/2
                require(moving.size > 24 and abs(moving.mean()+0.5-expected_x) <= 1, f"Unexpected motion at frame {i}")
                if original is not None:
                    ref = original.y.copy()
                    patch, dot = original.motion(i)
                    ref[patch] = dot
                    require(np.array_equal(y, ref) and np.array_equal(u, original.u) and np.array_equal(v, original.v),
                            f"Frame {i} differs from the 10-bit source")
            require(not proc.stdout.read(1), "Unexpected additional frames")
        except BaseException:
            proc.kill()
            raise
        if proc.wait():
            raise RuntimeError("Decoding failed")
    if d3d11:
        hardware = subprocess.check_output([
            "ffmpeg", "-v", "error", "-nostdin", "-hwaccel", "d3d11va", "-hwaccel_output_format", "d3d11",
            "-i", str(path), "-vf", "hwdownload,format=p010le,format=yuv420p10le",
            "-f", "hash", "-hash", "sha256", "-"
        ], encoding="ascii").strip().split("=")[-1]
        require(hardware == digest.hexdigest(), "D3D11VA output differed from software decoding")
        print(f"D3D11VA and software output matched: {hardware}")
    print("All frames passed. 660 distinct continuous grey codes.")
    for level, code in zip(STEPS, samples):
        print(f"{level:6g} nit  Y'={int(code):3d}  quantized={nits((int(code)-64)/876):9.4f} nit")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--verify-only", action="store_true", help="Inspect the bundled file without rewriting it")
    parser.add_argument("--d3d11", action="store_true", help="Also verify D3D11VA output against software decoding")
    args = parser.parse_args()
    for tool in ("ffmpeg", "ffprobe"):
        if shutil.which(tool) is None:
            parser.error(f"{tool} is not on PATH")
    if args.verify_only:
        verify(DEST, d3d11=args.d3d11)
        return
    WORK.mkdir(parents=True, exist_ok=True)
    DEST.parent.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(dir=WORK) as temp:
        path = Path(temp) / "HDR10.mp4"
        pattern = Pattern()
        encode(pattern, path)
        verify(path, pattern, args.d3d11)
        # TemporaryDirectory can carry a sandbox-only DACL on Windows. Stage a new
        # sibling with normal directory inheritance before the atomic replacement.
        stage = DEST.with_name(f".{DEST.name}.{uuid.uuid4().hex}.tmp")
        try:
            with path.open("rb") as source, stage.open("xb") as output:
                shutil.copyfileobj(source, output)
            stage.replace(DEST)
        finally:
            stage.unlink(missing_ok=True)
    print(f"Wrote {DEST}")


if __name__ == "__main__":
    main()
