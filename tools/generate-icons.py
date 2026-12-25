#!/usr/bin/env python3
"""Builds every app icon from the master /icon.png.

Outputs (src/Octopus.App/Assets/Icon/):
  octopus.ico   Windows: the exe icon (explorer, taskbar, task manager), PNG frames 16..256
  octopus.icns  macOS: for an .app bundle (an unbundled run gets its Dock icon from dock.png)
  octopus.png   512 px window icon (Avalonia Window.Icon: Windows title bar/taskbar, Linux)
  dock.png      512 px macOS Dock icon, with the transparent margin the Dock expects (set at run time by MacAppIcon)

Note: `src/Octopus.App/Assets/Icon/logo.png` (512 px transparent-background in-app logo for the sidebar head and
empty/welcome views) is maintained as a separate transparent cutout so it sits cleanly on both light and dark surfaces.

Mobile outputs:
  Android Resources/mipmap-*/octopus.png (48–192 px)
  iOS Assets.xcassets/AppIcon.appiconset/icon-1024.png (opaque RGB)
  HarmonyOS AppScope/resources/base/media/app_icon.png (1024 px opaque RGB)
  HarmonyOS entry/src/main/resources/base/media/start_icon.png (256 px rounded startWindowIcon)

Usage: python3 tools/generate-icons.py   (needs Pillow and macOS iconutil)
"""
import io
import struct
import subprocess
import tempfile
from pathlib import Path

from PIL import Image, ImageDraw

ROOT = Path(__file__).resolve().parent.parent
SOURCE = ROOT / "icon.png"
OUT = ROOT / "src" / "Octopus.App" / "Assets" / "Icon"
ANDROID = ROOT / "src" / "Octopus.Mobile.Android" / "Resources"
IOS_ICON = ROOT / "src" / "Octopus.Mobile.iOS" / "Assets.xcassets" / "AppIcon.appiconset" / "icon-1024.png"
OHOS_APP_ICON = ROOT / "packaging" / "ohos" / "Hap-template" / "AppScope" / "resources" / "base" / "media" / "app_icon.png"
OHOS_START_ICON = (
    ROOT / "packaging" / "ohos" / "Hap-template" / "entry" / "src" / "main" / "resources" / "base" / "media" / "start_icon.png"
)

CORNER = 0.2237  # the macOS app-icon corner radius, as a share of the tile


def rounded(master: Image.Image, size: int, inset: float = 0.0) -> Image.Image:
    """The master as a size x size RGBA tile; `inset` is the transparent margin (a share of size) around it."""
    tile = round(size * (1 - 2 * inset))
    art = master.resize((tile, tile), Image.LANCZOS).convert("RGBA")
    # Antialiased mask: drawn 8x, then reduced.
    scale = 8
    mask = Image.new("L", (tile * scale, tile * scale), 0)
    ImageDraw.Draw(mask).rounded_rectangle((0, 0, tile * scale - 1, tile * scale - 1), radius=tile * scale * CORNER, fill=255)
    art.putalpha(mask.resize((tile, tile), Image.LANCZOS))
    canvas = Image.new("RGBA", (size, size), (0, 0, 0, 0))
    offset = (size - tile) // 2
    canvas.paste(art, (offset, offset))
    return canvas


def png_bytes(image: Image.Image, quantize: bool = True) -> bytes:
    out = image
    if quantize:
        out = image.quantize(colors=256, method=Image.Quantize.FASTOCTREE, dither=Image.Dither.FLOYDSTEINBERG)
    buffer = io.BytesIO()
    out.save(buffer, "PNG", optimize=True, compress_level=9)
    return buffer.getvalue()


def dib_ico_frame(image: Image.Image) -> bytes:
    """Encodes an RGBA image as a standard 32-bit BGRA BMP/DIB frame with a 1-bit AND mask for Windows ICO."""
    rgba = image.convert("RGBA")
    width, height = rgba.size
    pixels = rgba.tobytes()

    # ICO DIB stores bottom-up BGRA XOR pixels followed by a bottom-up 1-bit AND mask padded to 4-byte rows.
    and_stride = ((width + 31) // 32) * 4
    xor_buf = bytearray(width * height * 4)
    and_buf = bytearray(and_stride * height)

    for dst_y in range(height):
        src_y = height - 1 - dst_y
        src_row = src_y * width * 4
        dst_row = dst_y * width * 4
        and_row = dst_y * and_stride
        for x in range(width):
            sp = src_row + x * 4
            dp = dst_row + x * 4
            r = pixels[sp]
            g = pixels[sp + 1]
            b = pixels[sp + 2]
            a = pixels[sp + 3]
            xor_buf[dp] = b
            xor_buf[dp + 1] = g
            xor_buf[dp + 2] = r
            xor_buf[dp + 3] = a
            if a == 0:
                and_buf[and_row + (x >> 3)] |= 0x80 >> (x & 7)

    # BITMAPINFOHEADER (40 bytes): biHeight is doubled to account for XOR + AND masks.
    bmp_header = struct.pack(
        "<IiiHHIIiiII",
        40,
        width,
        height * 2,
        1,
        32,
        0,
        len(xor_buf) + len(and_buf),
        0,
        0,
        0,
        0,
    )
    return bmp_header + bytes(xor_buf) + bytes(and_buf)


def write_ico(path: Path, frames: dict[int, bytes]) -> None:
    sizes = sorted(frames)
    header = struct.pack("<HHH", 0, 1, len(sizes))
    offset = 6 + 16 * len(sizes)
    entries, blobs = b"", b""
    for size in sizes:
        data = frames[size]
        # Width/height 0 means 256. Small frames (<256) are uncompressed 32-bit DIBs; 256x256 is 32-bit RGBA PNG.
        entries += struct.pack("<BBBBHHII", size % 256, size % 256, 0, 0, 1, 32, len(data), offset)
        blobs += data
        offset += len(data)
    path.write_bytes(header + entries + blobs)


def main() -> None:
    master = Image.open(SOURCE).convert("RGB")
    OUT.mkdir(parents=True, exist_ok=True)

    # Standard Windows 10/11 multi-DPI icon set: 16..128 as 32-bit BGRA DIB (for 100/125/150/200% DPI & Win32 GDI/Shell),
    # and 256x256 as unquantized 32-bit TrueColor RGBA PNG (color_type=6).
    ico: dict[int, bytes] = {}
    for size in (16, 20, 24, 32, 40, 48, 64, 128):
        ico[size] = dib_ico_frame(rounded(master, size))
    ico[256] = png_bytes(rounded(master, 256), quantize=False)
    write_ico(OUT / "octopus.ico", ico)

    # macOS icons keep a transparent margin (824 of 1024) so the dock does not show them larger than their neighbours.
    # Built with iconutil: the small legacy types (icp4/5/6) are not read as PNG by macOS and show up as colour noise.
    with tempfile.TemporaryDirectory() as tmp:
        iconset = Path(tmp) / "octopus.iconset"
        iconset.mkdir()
        for base in (16, 32, 128, 256, 512):
            for scale in (1, 2):
                name = f"icon_{base}x{base}{'@2x' if scale == 2 else ''}.png"
                (iconset / name).write_bytes(png_bytes(rounded(master, base * scale, inset=100 / 1024)))
        subprocess.run(["iconutil", "-c", "icns", str(iconset), "-o", str(OUT / "octopus.icns")], check=True)

    (OUT / "octopus.png").write_bytes(png_bytes(rounded(master, 512), quantize=False))
    (OUT / "dock.png").write_bytes(png_bytes(rounded(master, 512, inset=100 / 1024)))

    mobile_icons = []
    for density, size in (("mdpi", 48), ("hdpi", 72), ("xhdpi", 96), ("xxhdpi", 144), ("xxxhdpi", 192)):
        path = ANDROID / f"mipmap-{density}" / "octopus.png"
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_bytes(png_bytes(rounded(master, size)))
        mobile_icons.append(path)

    # iOS and HarmonyOS apply the corner mask themselves and expect an opaque square RGB PNG.
    opaque_1024 = png_bytes(master.resize((1024, 1024), Image.LANCZOS), quantize=False)
    IOS_ICON.write_bytes(opaque_1024)
    mobile_icons.append(IOS_ICON)

    OHOS_APP_ICON.parent.mkdir(parents=True, exist_ok=True)
    OHOS_APP_ICON.write_bytes(opaque_1024)
    mobile_icons.append(OHOS_APP_ICON)

    OHOS_START_ICON.parent.mkdir(parents=True, exist_ok=True)
    OHOS_START_ICON.write_bytes(png_bytes(rounded(master, 256)))
    mobile_icons.append(OHOS_START_ICON)

    for file in sorted([*OUT.iterdir(), *mobile_icons]):
        print(f"{file.relative_to(ROOT)}  {file.stat().st_size:,} bytes")


if __name__ == "__main__":
    main()
