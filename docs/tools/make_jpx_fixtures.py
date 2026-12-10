"""Generate the JPEG 2000 fixtures the framing tests read.

The fixtures are written by OpenJPEG through Pillow, the same encoder the JPEG and CCITT slices use, and each
carries the pixels Pillow decodes from it beside it (``*.expected.bin``). Run it from a checkout with Pillow
available::

    uv run --with pillow python docs/tools/make_jpx_fixtures.py

The output is deterministic for a given Pillow version: the pixel patterns are fixed, and the version that
produced the committed fixtures (13.0.0) is recorded in ``docs/adr/0005-image-filter-decoders.md``. A newer
Pillow may write different bytes, which is why the fixtures are committed and this script is how they are
regenerated rather than edited by hand.
"""

from __future__ import annotations

import argparse
from pathlib import Path

from PIL import Image

REPO_ROOT = Path(__file__).resolve().parents[2]
DEFAULT_OUT = REPO_ROOT / "tests" / "SharpCorePDF.Tests" / "Assets" / "jpx"


def gray(x: int, y: int) -> int:
    """A deterministic 8-bit grayscale pattern."""
    return (x * 16 + y) % 256


def rgb(x: int, y: int) -> tuple[int, int, int]:
    """A deterministic 8-bit RGB pattern with distinct channels."""
    return ((x * 17) % 256, (y * 13) % 256, (x * y) % 256)


def build_gray() -> Image.Image:
    image = Image.new("L", (16, 16))
    pixels = image.load()
    for y in range(16):
        for x in range(16):
            pixels[x, y] = gray(x, y)
    return image


def build_rgb() -> Image.Image:
    image = Image.new("RGB", (16, 16))
    pixels = image.load()
    for y in range(16):
        for x in range(16):
            pixels[x, y] = rgb(x, y)
    return image


def write(image: Image.Image, folder: Path, name: str, **options: object) -> None:
    path = folder / name
    image.save(path, format="JPEG2000", **options)

    with Image.open(path) as decoded:
        decoded.load()
        mode, size = decoded.mode, decoded.size
        expected = decoded.tobytes()

    (folder / f"{name}.expected.bin").write_bytes(expected)
    print(f"{name}: {mode} {size} {path.stat().st_size} bytes")


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--out", type=Path, default=DEFAULT_OUT, help="the folder the fixtures are written to")
    args = parser.parse_args()

    args.out.mkdir(parents=True, exist_ok=True)

    grayscale = build_gray()
    colour = build_rgb()

    write(grayscale, args.out, "jpx-gray-reversible.jp2", irreversible=False, num_resolutions=1)
    write(colour, args.out, "jpx-rgb-reversible.jp2", irreversible=False, num_resolutions=1)
    write(colour, args.out, "jpx-rgb-lossy.jp2", irreversible=True, quality_mode="rates", quality_layers=[20])
    write(grayscale, args.out, "jpx-gray-raw.j2k", irreversible=False, num_resolutions=1, no_jp2=True)
    write(colour, args.out, "jpx-rgb-tiled.jp2", irreversible=False, num_resolutions=1, tile_size=(8, 8))


if __name__ == "__main__":
    main()
