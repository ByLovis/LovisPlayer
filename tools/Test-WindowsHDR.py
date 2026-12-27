"""Run the LovisPlayer graphics test with HDR temporarily enabled on the primary monitor.

No display state is changed by default. Requires Python 3.10+ and Windows 11 24H2 or later.
Pass --temporary-hdr and --fixtures with a directory from Test-Playback.ps1 to run.
The normal player never requests a global setting change.
"""
import argparse
import ctypes as c
from pathlib import Path
import struct
import subprocess
import sys
import time


def check(status: int) -> None:
    if status != 0:
        raise c.WinError(status)


def packet(kind: int, size: int, identity: bytes) -> c.Array:
    return c.create_string_buffer(struct.pack("<II", kind, size) + identity, size)


def primary_target() -> bytes:
    # DISPLAYCONFIG_PATH_INFO is 72 bytes. Match the GDI source name to the primary HMONITOR.
    from ctypes.wintypes import POINT

    user.MonitorFromPoint.argtypes = (POINT, c.c_uint)
    user.MonitorFromPoint.restype = c.c_void_p
    monitor = user.MonitorFromPoint(POINT(0, 0), 1)
    info = c.create_string_buffer(struct.pack("<I", 104), 104)
    if not user.GetMonitorInfoW(c.c_void_p(monitor), info):
        raise c.WinError()
    name = info.raw[40:].decode("utf-16le").split("\0", 1)[0]
    count, modes = c.c_uint(), c.c_uint()
    check(user.GetDisplayConfigBufferSizes(2, c.byref(count), c.byref(modes)))
    paths = c.create_string_buffer(72 * count.value)
    mode_data = c.create_string_buffer(64 * modes.value)
    check(user.QueryDisplayConfig(2, c.byref(count), paths, c.byref(modes), mode_data, None))
    matches = []
    for idx in range(count.value):
        path = paths.raw[72 * idx:72 * (idx + 1)]
        source = packet(1, 84, path[:12])
        check(user.DisplayConfigGetDeviceInfo(source))
        if source.raw[20:].decode("utf-16le").split("\0", 1)[0] == name:
            matches.append(path[20:32])
    if len(matches) != 1:
        raise RuntimeError("Cannot isolate a single primary monitor. No changes were made.")
    return matches[0]


def read(target: bytes) -> tuple[bool, bool, int, int]:
    # GET_ADVANCED_COLOR_INFO_2 distinguishes the user's preference and the active mode.
    data = packet(15, 36, target)
    check(user.DisplayConfigGetDeviceInfo(data))
    flags, _, bits, mode = struct.unpack_from("<IIII", data.raw, 20)
    return bool(flags & 16), bool(flags & 32), mode, bits


def write(target: bytes, enabled: bool) -> None:
    data = packet(16, 24, target)
    struct.pack_into("<I", data, 20, int(enabled))
    check(user.DisplayConfigSetDeviceInfo(data))


def wait_state(target: bytes, enabled: bool, mode: int, timeout: float = 12) -> tuple:
    start = time.monotonic()
    while time.monotonic() < start + timeout:
        time.sleep(0.25)
        try:
            result = read(target)
            if result[1:3] == (enabled, mode):
                return result
        except OSError:
            pass
    raise RuntimeError("Windows did not report the expected active color mode.")


def run() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--fixtures", type=Path)
    parser.add_argument("--temporary-hdr", action="store_true")
    parser.add_argument("--hud-fixtures", type=Path, help="also verify the DWM-cloaked player and glass HUD with the 4K60 endurance clip")
    args = parser.parse_args()
    target = primary_target()
    original = read(target)
    print("Primary monitor (supported, user HDR, mode 0=SDR/1=WCG/2=HDR, bits):", original, flush=True)
    if not args.temporary_hdr:
        return 0
    binary = (Path(__file__).resolve().parents[1] / "tests" / "LovisPlayer.Tests" / "bin" /
              "Release" / "net10.0-windows" / "LovisPlayer.Tests.dll")
    if not binary.is_file() or not args.fixtures or not (args.fixtures / "synthetic-pq.mkv").is_file():
        raise ValueError("Build Release tests and generate fixtures before changing the display.")
    hud = (binary.parents[4] / "LovisPlayer.UiTests" / "bin" / "Release" /
           "net10.0-windows" / "LovisPlayer.UiTests.dll")
    if args.hud_fixtures and (not hud.is_file() or not (args.hud_fixtures / "synthetic-pq-100s.mkv").is_file()):
        raise ValueError("The optional HUD check needs Release UI tests and the local endurance fixtures.")
    if not (args.fixtures / "synthetic-hlg.mkv").is_file():
        raise ValueError("Missing HLG fixture. No display change has been made.")
    if not original[0] or original[1] != (original[2] == 2):
        raise RuntimeError("HDR is unsupported or the monitor is transitioning.")
    try:
        if not original[1]:
            write(target, True)
        print("Active HDR:", wait_state(target, True, 2), flush=True)
        time.sleep(1)
        if primary_target() != target:
            raise RuntimeError("Primary display changed.")
        status = subprocess.run(["dotnet", str(binary), "--playback-probe", str(args.fixtures.resolve())],
                                timeout=60, check=False).returncode
        if status != 0 or not args.hud_fixtures:
            return status
        if primary_target() != target or read(target)[2] != 2:
            raise RuntimeError("Primary display or color mode changed during the probe.")
        return subprocess.run(["dotnet", str(hud), "--measure-hud", str(args.hud_fixtures.resolve())],
                              timeout=35, check=False).returncode
    finally:
        # Target the exact original adapter and output, never whichever monitor is now primary.
        if not original[1]:
            for attempt in range(3):
                try:
                    write(target, False)
                    break
                except OSError:
                    if attempt == 2:
                        raise
                    time.sleep(1)
        current = wait_state(target, original[1], original[2])
        print("Restored:", current, flush=True)
        if current != original:
            raise RuntimeError("Active mode was restored but display properties changed.")


if __name__ == "__main__":
    if sys.platform != "win32" or c.sizeof(c.c_void_p) != 8:
        sys.exit("64-bit Windows required.")
    user = c.WinDLL("user32", use_last_error=True)
    sys.exit(run())
