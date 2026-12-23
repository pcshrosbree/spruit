#!/usr/bin/env python3
"""Tests for tools/brand/check_assets.py. Each case breaks one thing and expects exactly that problem.

Run from the repository root: python3 -I tools/brand/test_check_assets.py
"""

from __future__ import annotations

import contextlib
import importlib.util
import io
import json
import os
import pathlib
import signal
import struct
import subprocess
import sys
import tempfile
import unittest
import zlib
from typing import Callable, Iterator, Union
from unittest import mock

sys.dont_write_bytecode = True  # importing check_assets.py must not leave a __pycache__ in the clone
_HERE = pathlib.Path(__file__).resolve().parent
_spec = importlib.util.spec_from_file_location("check_assets", _HERE / "check_assets.py")
assert _spec is not None and _spec.loader is not None
ca = importlib.util.module_from_spec(_spec)
_spec.loader.exec_module(ca)

ASSETS = _HERE.parent.parent / "assets"
KNOWN = _HERE / "known-failures.txt"
SIG = b"\x89PNG\r\n\x1a\n"
NS = 'xmlns="http://www.w3.org/2000/svg"'
INK = "#17625A"  # Water, in the palette
OFF = "#123456"  # in no palette here
PALETTE_FAIL = "svg.palette logo/spruit-a.svg: colours outside the palette: #123456\n"

Alpha = Union[int, Callable[[int, int], int]]


# --------------------------------------------------------------------------
# Builders


def chunk(kind: bytes, body: bytes) -> bytes:
    crc = zlib.crc32(kind + body) & 0xFFFFFFFF
    return struct.pack(">I", len(body)) + kind + body + struct.pack(">I", crc)


def ihdr(w: int, h: int, depth: int = 8, ctype: int = 6, interlace: int = 0,
         comp: int = 0, filt: int = 0) -> bytes:
    return chunk(b"IHDR", struct.pack(">IIBBBBB", w, h, depth, ctype, comp, filt, interlace))


def png(header: bytes, raw: bytes, *extra: bytes) -> bytes:
    """A PNG from its IHDR chunk, its uncompressed image data and any chunks before IDAT."""
    return SIG + header + b"".join(extra) + chunk(b"IDAT", zlib.compress(raw)) + chunk(b"IEND", b"")


def rgba(w: int, h: int, alpha: Alpha = 255, *extra: bytes) -> bytes:
    """An 8-bit RGBA PNG, every row filter 0; alpha is a number or a function of (x, y)."""
    a = alpha if callable(alpha) else (lambda x, y: alpha)
    rows = [b"\0" + bytes(v for x in range(w) for v in (10, 20, 30, a(x, y))) for y in range(h)]
    return png(ihdr(w, h), b"".join(rows), *extra)


def pixel(x: int, y: int, c: int) -> int:
    """A sample that varies with position and channel, so that every filter has work to do."""
    return (x * 7 + y * 13 + c * 29) % 256


def paeth(a: int, b: int, c: int) -> int:
    p = a + b - c
    pa, pb, pc = abs(p - a), abs(p - b), abs(p - c)
    if pa <= pb and pa <= pc:
        return a
    return b if pb <= pc else c


def filtered(rows: list[bytes], ftype: int, bpp: int) -> bytes:
    """Encode rows with one PNG filter type, as an encoder would."""
    out = b""
    prev = bytes(len(rows[0]))
    for line in rows:
        enc = bytearray()
        for i, x in enumerate(line):
            a = line[i - bpp] if i >= bpp else 0
            b = prev[i]
            c = prev[i - bpp] if i >= bpp else 0
            pred = [0, a, b, (a + b) >> 1, paeth(a, b, c)][ftype]
            enc.append((x - pred) & 0xFF)
        out += bytes([ftype]) + bytes(enc)
        prev = line
    return out


def svg(body: str = f'<rect width="10" height="10" fill="{INK}"/>', attrs: str = "",
        size: str = 'width="10" height="10" viewBox="0 0 10 10"') -> bytes:
    return f"<svg {NS} {size} {attrs}>{body}</svg>".encode()


def fails(res: object, kind: str = "FAIL") -> list[tuple[str, str]]:
    return sorted((c, p) for k, c, p, _ in res.items if k == kind)


def message(res: object, check: str) -> str:
    found = [m for k, c, _, m in res.items if k == "FAIL" and c == check]
    assert len(found) == 1, found
    return found[0]


def svg_result(data: bytes, palette: list[str] | None = None) -> tuple[object, object]:
    res = ca.Results()
    size = ca.check_svg("logo/a.svg", data, ca.DEFAULT_PALETTE if palette is None else palette,
                        res, {})
    return res, size


def png_result(rel: str, data: bytes) -> tuple[object, object]:
    res = ca.Results()
    return res, ca.check_png(rel, data, "spruit", res)


def expected_names() -> list[str]:
    """One name for each required file, and the files an installed folder adds."""
    req, _, _ = ca.expected_set("spruit")
    return sorted([alts[0] for alts, _ in req] + ca.INSTALLED_EXTRA)


def write_tree(root: pathlib.Path, files: dict[str, bytes]) -> None:
    for rel, data in files.items():
        path = root / rel
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_bytes(data)


# --------------------------------------------------------------------------
# The expected set


class ListTest(unittest.TestCase):
    def check(self, names: list[str], installed: bool = True) -> object:
        res = ca.Results()
        assets = [n for n in names if not (installed and n in ca.INSTALLED_EXTRA)]
        ca.check_list(names, assets, "spruit", installed, res)
        return res

    def test_spruit_assets_are_the_expected_set(self) -> None:
        # Spruit's own files against the expected set, less the list failures that
        # known-failures.txt lists, as just repo-check applies them.
        files, refused = ca.usable_files(str(ASSETS), False)
        self.assertEqual(refused, [])
        res = self.check(files)
        known = {k for k in ca.read_known(str(KNOWN)) if k.startswith("list.")}
        items = ca.apply_known(res.items, known)
        self.assertEqual([i for i in items if i[0] in ("FAIL", "STALE", "DOUBT")], [])

    def test_expected_set_passes(self) -> None:
        self.assertEqual(fails(self.check(expected_names())), [])

    def test_missing_file(self) -> None:
        names = [n for n in expected_names() if n != "docs-icons/gap-24.svg"]
        self.assertEqual(fails(self.check(names)), [("list.missing", "docs-icons/gap-24.svg")])

    def test_missing_package_icon(self) -> None:
        for ext in ["svg", "png"]:
            with self.subTest(ext=ext):
                gone = f"icon/spruit-icon-eventhubs-128-dark.{ext}"
                res = self.check([n for n in expected_names() if n != gone])
                self.assertEqual(fails(res), [("list.missing", gone)])

    def test_both_alternatives_present(self) -> None:
        names = expected_names() + ["icon/spruit-icon-16-dark.png"]
        names.remove("icon/spruit-icon-16-dark.png")
        names += ["icon/spruit-icon-dark-16.png"]
        res = self.check(names + ["icon/spruit-icon-16-dark.png"])
        self.assertEqual(fails(res), [("list.unexpected", "icon/spruit-icon-dark-16.png")])

    def test_stray_file(self) -> None:
        res = self.check(expected_names() + ["boards/08-extra.png"])
        self.assertEqual(fails(res), [("list.unexpected", "boards/08-extra.png")])

    def test_icon_svg_twin_is_allowed(self) -> None:
        self.assertEqual(fails(self.check(expected_names() + ["icon/favicon-48-dark.svg"])), [])

    def test_doubtful_file(self) -> None:
        res = self.check(expected_names() + ["icon/favicon-dark.svg"])
        self.assertEqual(fails(res), [])
        self.assertEqual(fails(res, "DOUBT"), [("list.doubtful", "icon/favicon-dark.svg")])

    def test_installed_folder_needs_its_extras(self) -> None:
        names = [n for n in expected_names() if n != "MANIFEST.tsv"]
        self.assertEqual(fails(self.check(names)), [("list.missing", "MANIFEST.tsv")])

    def test_folder_not_installed_needs_no_extras(self) -> None:
        names = [n for n in expected_names() if n not in ca.INSTALLED_EXTRA]
        self.assertEqual(fails(self.check(names, installed=False)), [])


# --------------------------------------------------------------------------
# Names


class NameTest(unittest.TestCase):
    def problems(self, rel: str) -> list[str]:
        res = ca.Results()
        ca.check_name(rel, "spruit", res)
        return [f"{c}: {m}" for _, c, _, m in res.items]

    def test_good_names(self) -> None:
        for rel in ["logo/spruit-symbol@2x.png", "icon/favicon.svg", "icon/favicon-48.png",
                    "icon/apple-touch-icon-180.png", "boards/01-identity.png",
                    "boards/03-integration-icons.png", "docs-icons/kafka-24-dark.svg",
                    "docs-site/docs-site-header.svg", "brand/spruit-brand-sheet.pdf"]:
            with self.subTest(rel=rel):
                self.assertEqual(self.problems(rel), [])

    def test_bad_names(self) -> None:
        cases = {
            "other/spruit-a.svg": "name.folder: not in one of the asset folders",
            "logo/x/spruit-a.svg": "name.folder: not in one of the asset folders",
            "logo/spruit-a": "name.rule: no file extension",
            "logo/spruit-a.gif": "name.rule: extension .gif is not svg, png or pdf",
            "logo/spruit-A.svg": "name.rule: not lower case words joined by single hyphens",
            "docs-icons/1-gap.svg": "name.rule: starts with a number",
            "boards/1-identity.png": "name.rule: starts with a number",
            "logo/codicil-a.svg": "name.rule: does not start with 'spruit-'",
            "logo/spruit-a@2x.svg": "name.rule: @2x on a file that is not PNG",
            "social/spruit-a-16-32.png": "name.rule: more than one size in the name",
            "brand/spruit-a-16.pdf": "name.rule: a size in the name of a PDF",
        }
        for rel, want in cases.items():
            with self.subTest(rel=rel):
                got = self.problems(rel)
                self.assertEqual(len(got), 1, got)
                self.assertTrue(got[0].startswith(want), got)

    def test_board_number_is_not_a_leading_digit_elsewhere(self) -> None:
        self.assertEqual(ca.board_number("boards/01-identity.png"), 3)
        self.assertEqual(ca.board_number("docs-icons/01-identity.png"), 0)
        self.assertEqual(ca.board_number("boards/x/01-identity.png"), 0)

    def test_name_size(self) -> None:
        cases = {"social/spruit-x-1200x630.png": (1200, 630), "icon/spruit-icon-16-dark.png": (16, 16),
                 "logo/spruit-symbol@2x.png": None, "boards/03-integration-icons.png": None,
                 "docs-icons/01-x.png": (1, 1)}
        for rel, want in cases.items():
            with self.subTest(rel=rel):
                self.assertEqual(ca.name_size(rel), want)

    def test_variant_of(self) -> None:
        cases = {
            "logo/spruit-symbol-dark@2x.png": ("logo/spruit-symbol@2x.png", "dark"),
            "logo/spruit-symbol-simple-mono-ink-16.png": ("logo/spruit-symbol-simple-16.png", "mono-ink"),
            "logo/spruit-lockup-stacked-mono-white.svg": ("logo/spruit-lockup-stacked.svg", "mono-white"),
            "logo/spruit-mono-x.svg": ("logo/spruit-mono-x.svg", ""),
            "boards/06-dark-theme-assets.png": ("boards/06-dark-theme-assets.png", ""),
        }
        for rel, want in cases.items():
            with self.subTest(rel=rel):
                self.assertEqual(ca.variant_of(rel), want)


# --------------------------------------------------------------------------
# PNG decoding


def decode_error(data: bytes) -> str:
    try:
        ca.decode_png(data)
    except ca.PNGError as e:
        return str(e)
    return "(decoded)"


class PNGDecodeTest(unittest.TestCase):
    def test_filters(self) -> None:
        w, h = 6, 5
        rows = [bytes(pixel(x, y, c) for x in range(w) for c in range(4)) for y in range(h)]
        want = [[pixel(x, y, 3) for x in range(w)] for y in range(h)]
        for ftype in range(5):
            with self.subTest(filter=ftype):
                img = ca.decode_png(png(ihdr(w, h), filtered(rows, ftype, 4)))
                self.assertEqual(img["alpha"], want)

    def test_paeth_tie(self) -> None:
        # For the last alpha byte, a = 0 (left), b = 3 (up), c = 2 (up-left): pa and pc tie at 1,
        # and Paeth's rule picks a. Picking c instead would decode 52, not 50.
        rows = [bytes([9, 2, 9, 3]), bytes([9, 0, 9, 50])]
        img = ca.decode_png(png(ihdr(2, 2, ctype=4), filtered(rows, 4, 2)))
        self.assertEqual(img["alpha"], [[2, 3], [0, 50]])

    def test_adam7(self) -> None:
        w, h = 10, 9
        raw = b""
        for x0, y0, dx, dy in ca.ADAM7:
            xs = list(range(x0, w, dx))
            for y in range(y0, h, dy):
                if xs:
                    raw += b"\0" + bytes(pixel(x, y, c) for x in xs for c in range(4))
        img = ca.decode_png(png(ihdr(w, h, interlace=1), raw))
        self.assertEqual(img["alpha"], [[pixel(x, y, 3) for x in range(w)] for y in range(h)])

    def test_sixteen_bit(self) -> None:
        w, h = 3, 2
        raw = b"".join(b"\0" + b"".join(struct.pack(">HHHH", 1, 2, 3, x * 1000 + y) for x in range(w))
                       for y in range(h))
        img = ca.decode_png(png(ihdr(w, h, depth=16), raw))
        self.assertEqual((img["maxa"], img["alpha"]), (65535, [[0, 1000, 2000], [1, 1001, 2001]]))

    def test_grey_and_alpha(self) -> None:
        raw = b"\0" + bytes([9, 0, 9, 200]) + b"\0" + bytes([9, 255, 9, 7])
        self.assertEqual(ca.decode_png(png(ihdr(2, 2, ctype=4), raw))["alpha"], [[0, 200], [255, 7]])

    def test_palette_with_transparency_at_two_bits(self) -> None:
        w, h = 5, 2
        idx = [[(x + y) % 4 for x in range(w)] for y in range(h)]
        raw = b""
        for row in idx:
            packed = bytearray(2)
            for x, i in enumerate(row):
                packed[x // 4] |= i << (6 - 2 * (x % 4))
            raw += b"\0" + bytes(packed)
        data = png(ihdr(w, h, depth=2, ctype=3), raw, chunk(b"PLTE", bytes(12)),
                   chunk(b"tRNS", bytes([0, 128, 255])))
        want = [[[0, 128, 255, 255][i] for i in row] for row in idx]
        self.assertEqual(ca.decode_png(data)["alpha"], want)

    def test_adam7_one_pixel(self) -> None:
        img = ca.decode_png(png(ihdr(1, 1, interlace=1), b"\0" + bytes([1, 2, 3, 77])))
        self.assertEqual(img["alpha"], [[77]])

    def test_opaque_palette_image(self) -> None:
        data = png(ihdr(2, 2, depth=2, ctype=3), b"\0\0\0\0", chunk(b"PLTE", bytes(3)))
        res, _ = png_result("social/spruit-a.png", data)
        self.assertEqual(fails(res), [])

    def test_grey_key_colour(self) -> None:
        raw = b"\0" + bytes([5, 6])
        img = ca.decode_png(png(ihdr(2, 1, ctype=0), raw, chunk(b"tRNS", struct.pack(">H", 5))))
        self.assertEqual(img["alpha"], [[0, 255]])

    def test_rgb_key_colour(self) -> None:
        raw = b"\0" + bytes([1, 2, 3, 1, 2, 4])
        img = ca.decode_png(png(ihdr(2, 1, ctype=2), raw, chunk(b"tRNS", struct.pack(">HHH", 1, 2, 3))))
        self.assertEqual(img["alpha"], [[0, 255]])

    def test_no_transparency_is_opaque(self) -> None:
        img = ca.decode_png(png(ihdr(2, 1, ctype=2), b"\0" + bytes(6)))
        self.assertEqual(img["alpha"], [[255, 255]])

    def test_text_chunks_are_kept(self) -> None:
        img = ca.decode_png(rgba(1, 1, 255, chunk(b"tEXt", b"Software\0x")))
        self.assertEqual(img["texts"], [("tEXt", b"Software\0x")])

    def test_structure_errors(self) -> None:
        good = rgba(2, 2)
        head = SIG + ihdr(2, 2)
        idat = chunk(b"IDAT", zlib.compress(b"\0" + bytes(8) + b"\0" + bytes(8)))
        iend = chunk(b"IEND", b"")
        cases = {
            "not a PNG signature": b"x" + good[1:],
            "truncated chunk header": SIG + b"\0\0\0\0",
            "truncated chunk b'IHDR'": SIG + ihdr(2, 2)[:20],
            "truncated chunk b'IEND'": head + idat + iend[:-1],
            "bad CRC in chunk 'IHDR'": SIG + ihdr(2, 2)[:-1] + b"\0" + idat + iend,
            "first chunk is not IHDR": SIG + chunk(b"tEXt", b"a\0b") + ihdr(2, 2)[0:] + idat + iend,
            "no IEND chunk": head + idat,
            "1 bytes after IEND": good + b"\0",
            "IHDR has length 12": SIG + chunk(b"IHDR", bytes(12)) + idat + iend,
        }
        for want, data in cases.items():
            with self.subTest(want=want):
                self.assertEqual(decode_error(data), want)

    def test_header_errors(self) -> None:
        raw = b"\0" + bytes(8)
        cases = {
            "zero width or height": png(ihdr(0, 1), raw),
            "zero width or height ": png(ihdr(2, 0), raw),
            "invalid colour type 5 with bit depth 8": png(ihdr(2, 1, ctype=5), raw),
            "invalid colour type 6 with bit depth 4": png(ihdr(2, 1, depth=4), raw),
            "invalid compression, filter or interlace method": png(ihdr(2, 1, comp=1), raw),
            "palette image without PLTE": png(ihdr(2, 1, ctype=3), b"\0\0\0"),
        }
        for want, data in cases.items():
            with self.subTest(want=want):
                self.assertEqual(decode_error(data), want.strip())
        for field in ("filt", "interlace"):
            with self.subTest(field=field):
                self.assertEqual(decode_error(png(ihdr(2, 1, **{field: 2}), raw)),
                                 "invalid compression, filter or interlace method")

    def test_data_errors(self) -> None:
        head = SIG + ihdr(2, 1)
        iend = chunk(b"IEND", b"")
        cases = {
            "no IDAT": head + iend,
            "zlib:": head + chunk(b"IDAT", b"not zlib") + iend,
            "image data too short": png(ihdr(2, 1), b"\0" + bytes(7)),
            "image data has 1 extra bytes": png(ihdr(2, 1), b"\0" + bytes(9)),
            "unknown filter type 5": png(ihdr(2, 1), b"\5" + bytes(8)),
        }
        for want, data in cases.items():
            with self.subTest(want=want):
                self.assertTrue(decode_error(data).startswith(want), decode_error(data))


# --------------------------------------------------------------------------
# One PNG file


class PNGFileTest(unittest.TestCase):
    def test_good_files(self) -> None:
        cases = {"logo/spruit-symbol.png": rgba(3, 3, 0), "icon/spruit-icon-16.png": rgba(16, 16),
                 "docs-icons/gap-24.png": rgba(24, 24, 0), "boards/01-identity.png": rgba(4, 2),
                 "docs-site/docs-site-header.png": rgba(840, 128)}
        for rel, data in cases.items():
            with self.subTest(rel=rel):
                res, size = png_result(rel, data)
                self.assertEqual(fails(res), [])
                self.assertEqual(size, ca.decode_png(data)["width"] and
                                 (ca.decode_png(data)["width"], ca.decode_png(data)["height"]))

    def test_decode_failure(self) -> None:
        res, size = png_result("logo/spruit-symbol.png", b"not a png")
        self.assertEqual((fails(res), size), ([("png.decode", "logo/spruit-symbol.png")], None))

    def test_size_in_name(self) -> None:
        res, _ = png_result("icon/spruit-icon-16.png", rgba(16, 15))
        self.assertEqual(fails(res), [("png.name-size", "icon/spruit-icon-16.png")])

    def test_docs_site_header_size(self) -> None:
        res, _ = png_result("docs-site/docs-site-header.png", rgba(840, 127))
        self.assertEqual(fails(res), [("png.size", "docs-site/docs-site-header.png")])

    def test_transparent_corners(self) -> None:
        w, h = 4, 3
        for cx, cy in [(0, 0), (w - 1, 0), (0, h - 1), (w - 1, h - 1)]:
            with self.subTest(corner=(cx, cy)):
                data = rgba(w, h, lambda x, y, cx=cx, cy=cy: 255 if (x, y) == (cx, cy) else 0)
                res, _ = png_result("logo/spruit-symbol.png", data)
                self.assertEqual(fails(res), [("png.corners", "logo/spruit-symbol.png")])

    def test_opaque_corners(self) -> None:
        w, h = 4, 3
        for cx, cy in [(0, 0), (w - 1, 0), (0, h - 1), (w - 1, h - 1)]:
            with self.subTest(corner=(cx, cy)):
                data = rgba(w, h, lambda x, y, cx=cx, cy=cy: 0 if (x, y) == (cx, cy) else 255)
                res, _ = png_result("boards/01-identity.png", data)
                self.assertEqual(fails(res), [("png.corners", "boards/01-identity.png")])

    def test_opaque_inside(self) -> None:
        res, _ = png_result("docs-site/docs-site-header.png",
                            rgba(840, 128, lambda x, y: 254 if (x, y) == (3, 2) else 255))
        self.assertEqual(fails(res), [("png.opaque", "docs-site/docs-site-header.png")])

    def test_no_corner_rule(self) -> None:
        res, _ = png_result("brand/spruit-brand-sheet.png", rgba(4, 4))
        self.assertEqual(fails(res), [])
        self.assertEqual(fails(res, "DOUBT"), [("png.corners", "brand/spruit-brand-sheet.png")])

    def test_text_chunk_is_reported(self) -> None:
        res, _ = png_result("logo/spruit-symbol.png", rgba(1, 1, 0, chunk(b"tEXt", b"Software\0x")))
        self.assertEqual(fails(res, "INFO"), [("png.text", "logo/spruit-symbol.png")])

    def test_corner_classes(self) -> None:
        cases = {
            "logo/spruit-symbol.png": "transparent", "docs-icons/gap-24.png": "transparent",
            "social/spruit-a.png": "opaque", "readme/spruit-a.png": "opaque",
            "slides/spruit-a.png": "opaque", "docs-site/docs-site-header.png": "opaque",
            "boards/01-identity.png": "opaque", "icon/spruit-icon-16.png": "opaque",
            "icon/spruit-maskable-512.png": "opaque", "icon/favicon-48.png": "opaque",
            "icon/apple-touch-icon-180.png": "opaque", "icon/spruit-profile-1024.png": "opaque",
            "brand/spruit-brand-sheet.png": None, "source/spruit-a.png": None,
        }
        for rel, want in cases.items():
            with self.subTest(rel=rel):
                self.assertEqual(ca.corner_class(rel, "spruit")[0], want)


# --------------------------------------------------------------------------
# SVG


class SVGTest(unittest.TestCase):
    def assert_one(self, data: bytes, check: str, detail: str) -> None:
        res, _ = svg_result(data)
        self.assertEqual(fails(res), [(check, "logo/a.svg")])
        self.assertIn(detail, message(res, check))

    def test_good_svg(self) -> None:
        res, size = svg_result(svg())
        self.assertEqual((fails(res), size), ([], (10.0, 10.0)))

    def test_not_svg(self) -> None:
        for data, detail in [(b"<svg", "not well-formed XML"),
                             (f"<g {NS}/>".encode(), "root element is <g>, not <svg>")]:
            with self.subTest(detail=detail):
                res, size = svg_result(data)
                self.assertEqual((fails(res), size), ([("svg.parse", "logo/a.svg")], None))
                self.assertIn(detail, message(res, "svg.parse"))

    def test_elements(self) -> None:
        cases = [
            ("svg.text", "<text>", "<text>a</text>"),
            ("svg.text", "<tspan>", "<tspan>a</tspan>"),
            ("svg.text", "<textPath>", "<textPath>a</textPath>"),
            ("svg.font", "<font>", "<font/>"),
            ("svg.font", "<font-face>", "<font-face/>"),
            ("svg.font", "<font-face-src>", "<font-face-src/>"),
            ("svg.font", "<font-face-uri>", "<font-face-uri/>"),
            ("svg.font", "<glyph>", "<glyph/>"),
            ("svg.image", "<image>", "<image/>"),
            ("svg.image", "<feImage>", "<feImage/>"),
            ("svg.script", "<script>", "<script/>"),
            ("svg.script", "<handler>", "<handler/>"),
            ("svg.link", "<a>", "<a/>"),
            ("svg.link", "<foreignObject>", "<foreignObject/>"),
            ("svg.link", "<iframe>", "<iframe/>"),
            ("svg.metadata", "<metadata>", "<metadata/>"),
            ("svg.metadata", "XML comment", "<!-- a -->"),
            ("svg.metadata", "processing instruction", "<?pi a?>"),
            ("svg.metadata", "element <b> in namespace http://www.w3.org/1999/xlink",
             '<xlink:b xmlns:xlink="http://www.w3.org/1999/xlink"/>'),
        ]
        for check, detail, body in cases:
            with self.subTest(body=body):
                self.assert_one(svg(body), check, detail)

    def test_doctype(self) -> None:
        self.assert_one(b"<!DOCTYPE svg>" + svg(), "svg.metadata", "DOCTYPE or ENTITY")

    def test_style_element(self) -> None:
        cases = [
            ("svg.font", "font in <style>", "<style>a{font-family:x}</style>"),
            ("svg.link", "@import in <style>", "<style>@import 'x';</style>"),
            ("svg.link", "url() to a non-local target in <style>", "<style>a{mask:url(x)}</style>"),
            ("svg.palette", OFF, f"<style>a{{fill:{OFF}}}</style>"),
        ]
        for check, detail, body in cases:
            with self.subTest(body=body):
                self.assert_one(svg(body), check, detail)

    def test_text_content(self) -> None:
        self.assert_one(svg("<desc>/home/x</desc>"), "svg.path", "text content '/home/x'")
        self.assert_one(svg("<desc>see https://x.org</desc>"), "svg.link", "URL in text content")
        self.assert_one(svg("<desc>figma.com</desc>"), "svg.link", "the Figma domain")

    def test_style_text_is_not_text_content(self) -> None:
        res, _ = svg_result(svg("<style>a{x:b.png}</style>"))
        self.assertEqual(fails(res), [])

    def test_attributes(self) -> None:
        cases = [
            ("svg.metadata", "attribute data-x", '<rect data-x="1"/>'),
            ("svg.script", "event attribute onclick", '<rect onclick="x"/>'),
            ("svg.script", "javascript: URL", '<rect class="javascript:x"/>'),
            ("svg.font", "attribute font-family='x'", '<rect font-family="x"/>'),
            ("svg.font", "attribute font='x'", '<rect font="x"/>'),
            ("svg.font", "style font-family", '<rect style="font-family:x"/>'),
            ("svg.font", "style font", '<rect style="font:x"/>'),
            ("svg.palette", OFF, f'<rect style="fill:{OFF}"/>'),
            ("svg.palette", OFF, f'<rect stroke="{OFF}"/>'),
            ("svg.image", "embedded data: URI", '<use href="data:x"/>'),
            ("svg.link", "href='x.svg#a'", '<use href="x.svg#a"/>'),
            ("svg.image", "embedded data: URI in class", '<rect class="data:x"/>'),
            ("svg.link", "url() to a non-local target in filter", '<rect filter="url(x)"/>'),
            ("svg.path", "attribute class='a.png'", '<rect class="a.png"/>'),
            ("svg.link", "URL in attribute class", '<rect class="https://x.org"/>'),
        ]
        for check, detail, body in cases:
            with self.subTest(body=body):
                self.assert_one(svg(body), check, detail)

    def test_attribute_namespace(self) -> None:
        res, _ = svg_result(svg('<rect x:a="1"/>', 'xmlns:x="urn:x"'))
        self.assertIn("attribute a in namespace urn:x", message(res, "svg.metadata"))

    def test_namespace_declaration(self) -> None:
        self.assert_one(svg(attrs='xmlns:x="urn:x"'), "svg.metadata", "namespace declaration urn:x")

    def test_allowed_attributes(self) -> None:
        for body in ['<path d="M1 1/home/"/>', '<use href="#a"/>', '<rect fill="url(#a)"/>',
                     '<rect transform="translate(1 1)"/>', '<rect fill="none"/>']:
            with self.subTest(body=body):
                res, _ = svg_result(svg(body))
                self.assertEqual(fails(res), [])

    def test_palette_off_by_choice(self) -> None:
        res, _ = svg_result(svg(f'<rect fill="{OFF}"/>'), palette=[])
        self.assertEqual(fails(res), [("svg.palette", "logo/a.svg")])
        res = ca.Results()
        ca.check_svg("logo/a.svg", svg(f'<rect fill="{OFF}"/>'), None, res, {})
        self.assertEqual(fails(res), [])

    def test_palette_matches_without_case(self) -> None:
        res, _ = svg_result(svg('<rect fill="#17625a"/>'), palette=["#17625a"])
        self.assertEqual(fails(res), [])

    def test_canvas(self) -> None:
        cases = [('width="12px" height="7"', (12.0, 7.0)), ('viewBox="0 0 5 6"', (5.0, 6.0)),
                 ('width="3" viewBox="0,0,5,6"', (3.0, 6.0)), ("", (None, None))]
        for size, want in cases:
            with self.subTest(size=size):
                res, got = svg_result(svg(size=size))
                self.assertEqual((fails(res), got), ([], want))

    def test_unreadable_viewbox(self) -> None:
        res, _ = svg_result(svg(size='viewBox="0 0 5"'))
        self.assertEqual(fails(res), [("svg.parse", "logo/a.svg")])


class ColourTest(unittest.TestCase):
    def test_norm_colour(self) -> None:
        cases = {
            "none": ("keyword", "none"), " currentColor ": ("keyword", "currentcolor"),
            "url(#g)": ("url", "url(#g)"), "#abc": ("#AABBCC", None), "#abcd": ("#AABBCC", 221),
            "#aabbcc": ("#AABBCC", None), "#aabbcc80": ("#AABBCC", 128), "#abcde": ("unknown", "#abcde"),
            "rgb(1, 2, 3)": ("#010203", None), "rgba(1,2,3,0.5)": ("#010203", "0.5"),
            "rgb(1 2 300)": ("unknown", "rgb(1 2 300)"), "white": ("#FFFFFF", None),
            "black": ("#000000", None), "red": ("unknown", "red"),
        }
        for value, want in cases.items():
            with self.subTest(value=value):
                self.assertEqual(ca.norm_colour(value), want)

    def test_unknown_colour_fails_the_palette(self) -> None:
        res, _ = svg_result(svg('<rect fill="red"/>'))
        self.assertIn("unknown:red", message(res, "svg.palette"))

    def test_css_decls(self) -> None:
        self.assertEqual(list(ca.css_decls("Fill: #fff; x; stroke:a:b")),
                         [("fill", "#fff"), ("stroke", "a:b")])


class ClipPathTest(unittest.TestCase):
    def palette_fails(self, body: str) -> list[tuple[str, str]]:
        res, _ = svg_result(svg(body))
        return fails(res)

    def test_white_in_a_clip_path_is_not_judged(self) -> None:
        body = '<clipPath id="c"><rect fill="white" style="stroke:#FFFFFF"/></clipPath>'
        self.assertEqual(self.palette_fails(body), [])

    def test_white_outside_a_clip_path_fails(self) -> None:
        self.assertEqual(self.palette_fails('<g><rect fill="white"/></g>'), [("svg.palette", "logo/a.svg")])

    def test_white_drawn_by_a_use_fails(self) -> None:
        body = '<clipPath id="c"><g id="s"><rect fill="white"/></g></clipPath><use href="#s"/>'
        self.assertEqual(self.palette_fails(body), [("svg.palette", "logo/a.svg")])

    def test_use_by_xlink_href_counts(self) -> None:
        body = ('<clipPath id="c"><rect id="s" fill="white"/></clipPath>'
                '<use xmlns:xlink="http://www.w3.org/1999/xlink" xlink:href="#s"/>')
        self.assertEqual(self.palette_fails(body), [("svg.palette", "logo/a.svg")])

    def test_use_inside_a_clip_path_draws_nothing(self) -> None:
        body = '<clipPath id="c"><rect id="s" fill="white"/><use href="#s"/></clipPath>'
        self.assertEqual(self.palette_fails(body), [])

    def test_style_element_in_a_clip_path_is_judged(self) -> None:
        body = '<clipPath id="c"><style>a{fill:white}</style></clipPath>'
        self.assertEqual(self.palette_fails(body), [("svg.palette", "logo/a.svg")])

    def test_census_records_clip_path_colours(self) -> None:
        census: dict = {}
        ca.check_svg("logo/a.svg", svg('<clipPath><rect fill="white"/></clipPath>'),
                     ca.DEFAULT_PALETTE, ca.Results(), census)
        self.assertEqual(census["logo/a.svg"]["clip_path_colours"], {"white": 1})


# --------------------------------------------------------------------------
# Links into Figma, PDF, and the folder walk


class FigmaLinkTest(unittest.TestCase):
    def found(self, rel: str, data: bytes, texts: list[bytes] | None = None) -> list[tuple[str, str]]:
        res = ca.Results()
        ca.check_figma_link(rel, data, texts or [], res)
        return fails(res)

    def test_in_the_file(self) -> None:
        self.assertEqual(self.found("logo/a.svg", b"x FIGMA.com x"), [("any.figma-link", "logo/a.svg")])

    def test_in_a_text_chunk(self) -> None:
        self.assertEqual(self.found("logo/a.png", b"x", [b"figma.com"]), [("any.figma-link", "logo/a.png")])

    def test_in_a_pdf_stream(self) -> None:
        data = b"%PDF-1.4\nstream\n" + zlib.compress(b"see figma.com") + b"endstream\n"
        self.assertEqual(self.found("brand/a.pdf", data), [("any.figma-link", "brand/a.pdf")])
        self.assertEqual(self.found("brand/a.svg", data), [])

    def test_text_chunk_payloads(self) -> None:
        cases = [
            (("tEXt", b"k\0v"), b"k\0v"),
            (("zTXt", b"k\0\0" + zlib.compress(b"figma")), b"k figma"),
            (("zTXt", b"k\0\0bad"), b"k\0\0bad"),
            (("iTXt", b"k\0\1\0en\0t\0" + zlib.compress(b"figma")), b"k figma"),
            (("iTXt", b"k\0\0\0en\0t\0figma"), b"k figma"),
            (("iTXt", b"k\0\1\0en\0t\0bad"), b"k bad"),
        ]
        for chunk_, want in cases:
            with self.subTest(chunk=chunk_):
                self.assertEqual(ca.png_text_blobs([chunk_]), [want])

    def test_inflate_pdf_streams(self) -> None:
        data = (b"stream\r\n" + zlib.compress(b"one") + b"endstream stream\nnot zlib endstream"
                b" stream\n" + zlib.compress(b"two"))
        self.assertEqual(ca.inflate_pdf_streams(data), [b"one"])


class FilesTest(unittest.TestCase):
    def run_files(self, files: dict[str, bytes]) -> tuple[object, dict, dict]:
        res = ca.Results()
        svg_sizes, png_sizes = ca.check_files(sorted(files), files, "spruit", ca.DEFAULT_PALETTE, res, {})
        return res, svg_sizes, png_sizes

    def test_sizes_and_kinds(self) -> None:
        res, svgs, pngs = self.run_files({"logo/spruit-a.svg": svg(), "logo/spruit-a.png": rgba(2, 2, 0),
                                          "logo/spruit-b.svg": b"<svg"})
        self.assertEqual((fails(res), svgs, pngs),
                         ([("svg.parse", "logo/spruit-b.svg")], {"logo/spruit-a.svg": (10.0, 10.0)},
                          {"logo/spruit-a.png": (2, 2)}))

    def test_figma_link_in_an_svg(self) -> None:
        res, _, _ = self.run_files({"logo/spruit-a.svg": svg('<desc>figma.com</desc>')})
        self.assertIn(("any.figma-link", "logo/spruit-a.svg"), fails(res))

    def test_figma_link_in_a_png(self) -> None:
        ztxt = chunk(b"zTXt", b"k\0\0" + zlib.compress(b"figma.com"))
        self.assertNotIn(b"figma", ztxt)
        res, _, _ = self.run_files({"logo/spruit-a.png": rgba(1, 1, 0, ztxt)})
        self.assertEqual(fails(res), [("any.figma-link", "logo/spruit-a.png")])

    def test_pdf(self) -> None:
        res, _, _ = self.run_files({"brand/spruit-a.pdf": b"%PDF-1.4 figma.com"})
        self.assertEqual(fails(res), [("any.figma-link", "brand/spruit-a.pdf")])
        self.assertEqual(fails(res, "DOUBT"), [("pdf.none", "brand/spruit-a.pdf")])
        res, _, _ = self.run_files({"brand/spruit-a.pdf": b"%PDX"})
        self.assertEqual(fails(res), [("pdf.header", "brand/spruit-a.pdf")])

    def test_usable_files(self) -> None:
        with tempfile.TemporaryDirectory() as d:
            write_tree(pathlib.Path(d), {"b/z.svg": b"", "b/a.svg": b"", "a.md": b"", "c/d/e.png": b""})
            self.assertEqual(ca.usable_files(d, False), (["a.md", "b/a.svg", "b/z.svg", "c/d/e.png"], []))


class CanvasTest(unittest.TestCase):
    def canvas(self, rel: str, size: tuple[float, float]) -> list[tuple[str, str]]:
        res = ca.Results()
        ca.check_canvas({rel: size}, "spruit", res)
        return fails(res)

    def test_canvas_rules(self) -> None:
        cases = [("source/spruit-icon.svg", (512, 512), []),
                 ("source/spruit-icon.svg", (512, 511), [("svg.canvas", "source/spruit-icon.svg")]),
                 ("logo/spruit-symbol-simple-dark.svg", (48, 48), []),
                 ("logo/spruit-symbol-simple-dark.svg", (47, 48),
                  [("svg.canvas", "logo/spruit-symbol-simple-dark.svg")]),
                 ("docs-site/docs-site-header.svg", (840, 128), []),
                 ("docs-site/docs-site-header.svg", (840, 129), [("svg.canvas", "docs-site/docs-site-header.svg")]),
                 ("logo/spruit-symbol.svg", (3, 4), [])]
        for rel, size, want in cases:
            with self.subTest(rel=rel, size=size):
                self.assertEqual(self.canvas(rel, size), want)


class PNGAgainstSVGTest(unittest.TestCase):
    def compare(self, pngs: dict, svgs: dict) -> object:
        res = ca.Results()
        ca.check_png_vs_svg(pngs, svgs, "spruit", res)
        return res

    def test_sizes(self) -> None:
        svgs = {"logo/spruit-wordmark.svg": (10.4, 5.0)}
        cases = [({"logo/spruit-wordmark.png": (10, 5)}, []),
                 ({"logo/spruit-wordmark.png": (11, 5)}, [("png.base-size", "logo/spruit-wordmark.png")]),
                 ({"logo/spruit-wordmark@2x.png": (21, 10)}, []),
                 ({"logo/spruit-wordmark@2x.png": (20, 10)}, [("png.2x-size", "logo/spruit-wordmark@2x.png")])]
        for pngs, want in cases:
            with self.subTest(pngs=pngs):
                self.assertEqual(fails(self.compare(pngs, svgs)), want)

    def test_no_svg_twin(self) -> None:
        for svgs in ({}, {"logo/spruit-wordmark.svg": (None, 5.0)}):
            with self.subTest(svgs=svgs):
                res = self.compare({"logo/spruit-wordmark.png": (10, 5)}, svgs)
                self.assertEqual(fails(res, "DOUBT"), [("png.vs-svg", "logo/spruit-wordmark.png")])

    def test_skipped(self) -> None:
        res = self.compare({"logo/spruit-symbol-simple-16.png": (16, 16), "icon/spruit-a.png": (1, 1)}, {})
        self.assertEqual(res.items, [])

    def test_base_height(self) -> None:
        res = self.compare({"logo/spruit-wordmark-dark.png": (10, 5)}, {"logo/spruit-wordmark-dark.svg": (10, 5)})
        self.assertEqual(fails(res, "INFO"), [("png.base-height", "logo/spruit-wordmark-dark.png")])
        res = self.compare({"logo/spruit-wordmark.png": (10, 72)}, {"logo/spruit-wordmark.svg": (10, 72)})
        self.assertEqual(res.items, [])


class PairTest(unittest.TestCase):
    def pairs(self, files: dict[str, bytes]) -> object:
        res = ca.Results()
        ca.check_pairs(sorted(files), files, "spruit", res)
        return res

    def test_twins(self) -> None:
        cases = [({"social/spruit-a.svg": b"1", "social/spruit-a-dark.svg": b"2"}, []),
                 ({"social/spruit-a-dark.svg": b"2"}, [("pair.twin", "social/spruit-a-dark.svg")]),
                 ({"social/spruit-a.svg": b"1"}, [("pair.twin", "social/spruit-a.svg")])]
        for files, want in cases:
            with self.subTest(files=files):
                self.assertEqual(fails(self.pairs(files)), want)

    def test_dark_only(self) -> None:
        # Only a listed package's own icon may lack its light twin.
        cases = {"icon/spruit-icon-core-128-dark.png": False, "icon/spruit-icon-core-128-dark.svg": False,
                 "icon/spruit-icon-other-128-dark.png": True, "icon/spruit-icon-core-64-dark.png": True,
                 "logo/spruit-icon-core-128-dark.png": True, "icon/spruit-icon-core-dark-128.png": True,
                 "icon/spruit-icon-core-128-dark.pdf": True}
        for rel, fail in cases.items():
            with self.subTest(rel=rel):
                res = ca.Results()
                ca.check_pairs([rel], {rel: b"1"}, "spruit", res)
                self.assertEqual(fails(res), [("pair.twin", rel)] if fail else [])

    def test_light_only(self) -> None:
        for rel in ["brand/spruit-brand-sheet.svg", "boards/01-identity.png", "boards/06-dark-theme-assets.png",
                    "docs-site/docs-site-header.svg", "source/spruit-symbol.svg", "icon/favicon.svg",
                    "icon/x.ico", "README.md", "MANIFEST.tsv"]:
            with self.subTest(rel=rel):
                self.assertEqual(fails(self.pairs({rel: b"1"})), [])

    def test_identical(self) -> None:
        res = self.pairs({"social/spruit-a.svg": b"1", "social/spruit-a-dark.svg": b"1"})
        self.assertEqual(fails(res), [("pair.identical", "social/spruit-a-dark.svg"),
                                      ("pair.identical", "social/spruit-a.svg")])

    def test_identical_mono(self) -> None:
        for other, variant in [("logo/spruit-a-mono-ink.svg", ""), ("logo/spruit-a-mono-white.svg", "-dark")]:
            with self.subTest(other=other):
                res = self.pairs({"logo/spruit-a%s.svg" % variant: b"1", other: b"1",
                                  "logo/spruit-a%s.svg" % ("-dark" if not variant else ""): b"2"})
                self.assertEqual(fails(res), [])
                self.assertEqual(len(fails(res, "DOUBT")), 1)

    def test_identical_across_families(self) -> None:
        res = self.pairs({"brand/spruit-a.svg": b"1", "brand/spruit-b.svg": b"1"})
        self.assertEqual(fails(res, "DOUBT"), [("pair.identical-other", "brand/spruit-a.svg")])


# --------------------------------------------------------------------------
# Known failures and the command line


class KnownTest(unittest.TestCase):
    def write(self, d: str, text: str) -> str:
        path = os.path.join(d, "known.txt")
        with open(path, "w", encoding="utf-8") as fh:
            fh.write(text)
        return path

    def test_read(self) -> None:
        with tempfile.TemporaryDirectory() as d:
            path = self.write(d, "# a comment\n\n  list.missing icon/favicon.svg: expected file is missing  \n")
            self.assertEqual(ca.read_known(path), {"list.missing icon/favicon.svg: expected file is missing"})

    def test_bad_lines(self) -> None:
        for text, want in [("list.missing\n", ":1: expected a check, a path, a colon and the message"),
                           ("list.missing icon/favicon.svg\n", ":1: expected a check, a path, a colon and the message"),
                           ("a b: m\n#\na b: m\n", ":3: listed twice")]:
            with self.subTest(text=text), tempfile.TemporaryDirectory() as d:
                with self.assertRaises(ValueError) as caught:
                    ca.read_known(self.write(d, text))
                self.assertTrue(str(caught.exception).endswith(want), caught.exception)

    def test_apply(self) -> None:
        items = [("FAIL", "a", "x", "m"), ("FAIL", "a", "x", "n"), ("FAIL", "a", "y", "m"),
                 ("FAIL", "b", "x", "m"), ("DOUBT", "c", "z", "m")]
        out = ca.apply_known(items, {"a x: m", "c z: m", "d w: gone"})
        self.assertEqual([(k, c, p, m) for k, c, p, m in out],
                         [("KNOWN", "a", "x", "m"), ("FAIL", "a", "x", "n"), ("FAIL", "a", "y", "m"),
                          ("FAIL", "b", "x", "m"), ("DOUBT", "c", "z", "m"),
                          ("STALE", "c", "z", "listed as a known failure (m), but it does not fail; "
                                              "remove it from the list"),
                          ("STALE", "d", "w", "listed as a known failure (gone), but it does not fail; "
                                              "remove it from the list")])


class MainTest(unittest.TestCase):
    def setUp(self) -> None:
        self.tmp = tempfile.TemporaryDirectory()
        self.root = pathlib.Path(self.tmp.name)
        self.folder = self.root / "assets"
        write_tree(self.folder, {"logo/spruit-a.svg": svg(), "logo/spruit-a-dark.svg": svg(attrs='id="d"')})

    def tearDown(self) -> None:
        self.tmp.cleanup()

    def main(self, *args: str) -> tuple[int, str, str]:
        out, err = io.StringIO(), io.StringIO()
        with contextlib.redirect_stdout(out), contextlib.redirect_stderr(err):
            code = ca.main([str(self.folder), "--no-list", *args])
        return code, out.getvalue(), err.getvalue()

    def known(self, text: str) -> str:
        path = self.root / "known.txt"
        path.write_text(text, encoding="utf-8")
        return str(path)

    def test_clean_folder(self) -> None:
        code, out, _ = self.main()
        self.assertEqual(code, 0)
        self.assertIn("SUMMARY files=2 failures=0 failed_paths=0 stale=0 known=0 doubts=0", out)

    def test_failure(self) -> None:
        (self.folder / "logo/spruit-a.svg").write_bytes(svg(f'<rect fill="{OFF}"/>'))
        code, out, _ = self.main()
        self.assertEqual(code, 1)
        self.assertIn("FAIL svg.palette logo/spruit-a.svg:", out)

    def test_known_failure(self) -> None:
        (self.folder / "logo/spruit-a.svg").write_bytes(svg(f'<rect fill="{OFF}"/>'))
        code, out, _ = self.main("--known", self.known(PALETTE_FAIL))
        self.assertEqual(code, 0)
        self.assertIn("KNOWN svg.palette logo/spruit-a.svg:", out)
        self.assertIn("failures=0 failed_paths=0 stale=0 known=1", out)

    def test_stale_known_failure(self) -> None:
        code, out, _ = self.main("--known", self.known(PALETTE_FAIL))
        self.assertEqual(code, 1)
        self.assertIn("STALE svg.palette logo/spruit-a.svg:", out)

    def test_unreadable_known_file(self) -> None:
        for path in [self.known("one-field\n"), str(self.root / "absent.txt")]:
            with self.subTest(path=path):
                code, _, err = self.main("--known", path)
                self.assertEqual(code, 2)
                self.assertIn("cannot read the known failures", err)

    def test_not_a_folder(self) -> None:
        out, err = io.StringIO(), io.StringIO()
        with contextlib.redirect_stdout(out), contextlib.redirect_stderr(err):
            self.assertEqual(ca.main([str(self.root / "absent")]), 2)

    def test_palette_options(self) -> None:
        (self.folder / "logo/spruit-a.svg").write_bytes(svg(f'<rect fill="{OFF}"/>'))
        self.assertEqual(self.main("--no-palette")[0], 0)
        self.assertEqual(self.main("--palette", f" {OFF},{INK} ,")[0], 0)
        self.assertEqual(self.main("--palette", INK)[0], 1)

    def test_no_info(self) -> None:
        write_tree(self.folder, {"logo/spruit-b.png": rgba(1, 1, 0, chunk(b"tEXt", b"k\0v")),
                                 "logo/spruit-b-dark.png": rgba(2, 2, 0)})
        self.assertIn("INFO png.text logo/spruit-b.png", self.main()[1])
        self.assertNotIn("INFO", self.main("--no-info")[1])

    def test_census(self) -> None:
        (self.folder / "logo/spruit-a.svg").write_bytes(svg('<clipPath><rect fill="white"/></clipPath>'))
        out = self.main("--census")[1]
        self.assertIn("CENSUS logo/spruit-a.svg: (no colours); in a clip path, not judged: white x1", out)

    def test_json(self) -> None:
        code, out, _ = self.main("--json")
        self.assertEqual(code, 0)
        data = json.loads(out)
        self.assertEqual(sorted(data["files"]), ["logo/spruit-a-dark.svg", "logo/spruit-a.svg"])
        self.assertEqual(data["palette"], ca.DEFAULT_PALETTE)

    def test_installed(self) -> None:
        write_tree(self.folder, {"README.md": b"x", "MANIFEST.tsv": b"x", "icon/favicon.ico": b"x",
                                 "icon/favicon-dark.ico": b"x"})
        self.assertEqual(self.main()[0], 1)  # the four files fail the name rules
        self.assertEqual(self.main("--installed")[0], 0)

    def test_default_palette_has_no_white(self) -> None:
        self.assertNotIn("#FFFFFF", ca.DEFAULT_PALETTE)
        self.assertEqual(len(set(ca.DEFAULT_PALETTE)), 11)


# --------------------------------------------------------------------------
# Files that are not read, and the file list from git


def can_link() -> bool:
    with tempfile.TemporaryDirectory() as d:
        try:
            (pathlib.Path(d) / "l").symlink_to(d)
        except (OSError, NotImplementedError):
            return False
    return True


LINKS = can_link()
CAN_FIFO = hasattr(os, "mkfifo") and hasattr(signal, "SIGALRM")


@contextlib.contextmanager
def deadline(seconds: int) -> Iterator[None]:
    """Fail, rather than wait for ever, if the body blocks (reading a named pipe)."""
    def expired(signum: int, frame: object) -> None:
        raise TimeoutError("the check blocked")

    old = signal.signal(signal.SIGALRM, expired)
    signal.alarm(seconds)
    try:
        yield
    finally:
        signal.alarm(0)
        signal.signal(signal.SIGALRM, old)


def scratch_env() -> dict[str, str]:
    """git's environment for a scratch repository: no GIT_* from an outer hook, and no
    user or system configuration or excludes file that could change what git lists."""
    env = {k: v for k, v in os.environ.items() if not k.startswith("GIT_")}
    env.update(GIT_CONFIG_GLOBAL=os.devnull, GIT_CONFIG_NOSYSTEM="1")
    env.update(GIT_CONFIG_COUNT="1", GIT_CONFIG_KEY_0="core.excludesFile", GIT_CONFIG_VALUE_0=os.devnull)
    return env


class RefusedTest(unittest.TestCase):
    def setUp(self) -> None:
        self.tmp = tempfile.TemporaryDirectory()
        self.folder = pathlib.Path(self.tmp.name) / "assets"
        write_tree(self.folder, {"logo/spruit-a.svg": svg()})

    def tearDown(self) -> None:
        self.tmp.cleanup()

    def usable(self) -> tuple[list[str], list[tuple[str, str]]]:
        return ca.usable_files(str(self.folder), False)

    @unittest.skipUnless(CAN_FIFO, "no named pipes or alarms here")
    def test_pipe_is_refused_unread(self) -> None:
        os.mkfifo(self.folder / "logo/spruit-b.svg")
        with deadline(5):
            code, out = run_main(self.folder, "--no-list")
        self.assertEqual(code, 1)
        self.assertIn("FAIL any.unusable logo/spruit-b.svg: is not a regular file; not read", out)

    @unittest.skipUnless(LINKS, "no symbolic links here")
    def test_linked_file_is_refused(self) -> None:
        (self.folder / "logo/spruit-b.svg").symlink_to(self.folder / "logo/spruit-a.svg")
        self.assertEqual(self.usable(), (["logo/spruit-a.svg"],
                                         [("logo/spruit-b.svg", "is below or is a symbolic link")]))

    @unittest.skipUnless(LINKS, "no symbolic links here")
    def test_dangling_link_is_refused(self) -> None:
        (self.folder / "logo/spruit-b.svg").symlink_to(self.folder / "absent.svg")
        self.assertEqual(self.usable()[1], [("logo/spruit-b.svg", "is below or is a symbolic link")])

    @unittest.skipUnless(LINKS, "no symbolic links here")
    def test_linked_folder_is_refused_not_followed(self) -> None:
        outside = pathlib.Path(self.tmp.name) / "outside"
        write_tree(outside, {"spruit-c.svg": svg()})
        (self.folder / "icon").symlink_to(outside)
        self.assertEqual(self.usable(), (["logo/spruit-a.svg"], [("icon", "is below or is a symbolic link")]))

    @unittest.skipUnless(LINKS, "no symbolic links here")
    def test_git_listed_file_below_a_link_is_refused(self) -> None:
        outside = pathlib.Path(self.tmp.name) / "outside"
        write_tree(outside, {"spruit-c.svg": svg()})
        (self.folder / "icon").symlink_to(outside)
        self.assertEqual(ca.unusable(str(self.folder), "icon/spruit-c.svg"), "is below or is a symbolic link")

    def test_absent_file_is_not_refused(self) -> None:
        self.assertEqual(ca.unusable(str(self.folder), "logo/absent.svg"), "")
        self.assertIsNone(ca.unusable(str(self.folder), "logo/spruit-a.svg"))

    def test_file_that_cannot_be_inspected(self) -> None:
        target = os.path.join(str(self.folder), "logo", "spruit-a.svg")
        real = os.lstat

        def lstat(path: object, *args: object, **kwargs: object) -> os.stat_result:
            if os.fspath(path) == target:  # type: ignore[arg-type]
                raise PermissionError(13, "Permission denied", str(path))
            return real(path, *args, **kwargs)  # type: ignore[arg-type]

        with mock.patch.object(ca.os, "lstat", lstat):
            self.assertEqual(self.usable(), ([], [("logo/spruit-a.svg", "cannot be read: Permission denied")]))

    def test_refused_file_counts_in_the_list(self) -> None:
        res = ca.Results()
        with mock.patch.object(ca, "usable_files", return_value=([], [("docs-icons/gap-24.svg", "x")])):
            res, _, _ = ca.run(str(self.folder), "spruit", ca.DEFAULT_PALETTE, True, False, None)
        self.assertIn(("any.unusable", "docs-icons/gap-24.svg"), fails(res))
        self.assertNotIn(("list.missing", "docs-icons/gap-24.svg"), fails(res))


class GitListTest(unittest.TestCase):
    def setUp(self) -> None:
        self.tmp = tempfile.TemporaryDirectory()
        self.root = pathlib.Path(self.tmp.name)
        self.folder = self.root / "assets"
        write_tree(self.folder, {"logo/spruit-a.svg": svg(), "logo/spruit-a-dark.svg": svg(attrs='id="d"'),
                                 "logo/.DS_Store": b"\0", "logo/spruit-u.svg": svg(attrs='id="u"')})
        (self.root / ".gitignore").write_text(".DS_Store\n")
        self.git("init", "-q")
        self.git("add", ".gitignore", "assets/logo/spruit-a.svg", "assets/logo/spruit-a-dark.svg")

    def tearDown(self) -> None:
        self.tmp.cleanup()

    def git(self, *args: str) -> None:
        subprocess.run(["git", *args], cwd=self.root, check=True, capture_output=True, env=scratch_env())

    def test_git_lists_tracked_and_untracked_but_not_ignored(self) -> None:
        with mock.patch.dict(os.environ, scratch_env(), clear=True):
            self.assertEqual(ca.usable_files(str(self.folder), True),
                             (["logo/spruit-a-dark.svg", "logo/spruit-a.svg", "logo/spruit-u.svg"], []))

    def test_tracked_file_gone_from_disk_is_left_to_the_list_check(self) -> None:
        (self.folder / "logo/spruit-a-dark.svg").unlink()
        with mock.patch.dict(os.environ, scratch_env(), clear=True):
            self.assertEqual(ca.usable_files(str(self.folder), True),
                             (["logo/spruit-a.svg", "logo/spruit-u.svg"], []))

    def test_walk_sees_the_ignored_file(self) -> None:
        self.assertIn("logo/.DS_Store", ca.usable_files(str(self.folder), False)[0])

    def test_main_with_git(self) -> None:
        with mock.patch.dict(os.environ, scratch_env(), clear=True):
            code, out = run_main(self.folder, "--no-list", "--git")
        self.assertNotIn(".DS_Store", out)
        self.assertIn("pair.twin logo/spruit-u.svg", out)  # the untracked file is checked
        self.assertEqual(code, 1)

    def test_git_failure_is_a_usage_error(self) -> None:
        with mock.patch.object(ca, "git_listed", side_effect=subprocess.CalledProcessError(128, "git")):
            code, _ = run_main(self.folder, "--git")
        self.assertEqual(code, 2)


def run_main(folder: pathlib.Path, *args: str) -> tuple[int, str]:
    out, err = io.StringIO(), io.StringIO()
    with contextlib.redirect_stdout(out), contextlib.redirect_stderr(err):
        code = ca.main([str(folder), *args])
    return code, out.getvalue()


# --------------------------------------------------------------------------
# What only the full run does, and the cases the readers found


class RunTest(unittest.TestCase):
    """Each case goes through main(), so that removing a call from run() fails it."""

    def setUp(self) -> None:
        self.tmp = tempfile.TemporaryDirectory()
        self.folder = pathlib.Path(self.tmp.name) / "assets"

    def tearDown(self) -> None:
        self.tmp.cleanup()

    def out(self, files: dict[str, bytes], *args: str) -> str:
        write_tree(self.folder, files)
        return run_main(self.folder, *args)[1]

    def test_list_check_runs(self) -> None:
        self.assertIn("FAIL list.missing boards/01-identity.png:", self.out({"logo/spruit-symbol.svg": svg()}))

    def test_canvas_check_runs(self) -> None:
        self.assertIn("FAIL svg.canvas source/spruit-icon.svg:",
                      self.out({"source/spruit-icon.svg": svg(), "source/spruit-icon-dark.svg": svg(attrs='id="d"')},
                               "--no-list"))

    def test_png_against_svg_runs(self) -> None:
        self.assertIn("FAIL png.base-size logo/spruit-a.png:",
                      self.out({"logo/spruit-a.svg": svg(), "logo/spruit-a.png": rgba(9, 10, 0),
                                "logo/spruit-a-dark.svg": svg(attrs='id="d"'),
                                "logo/spruit-a-dark.png": rgba(10, 10, 0)}, "--no-list"))

    def test_pair_check_runs(self) -> None:
        self.assertIn("FAIL pair.twin social/spruit-a.svg:", self.out({"social/spruit-a.svg": svg()}, "--no-list"))

    def test_no_info_hides_every_info(self) -> None:
        files = {"logo/spruit-wordmark.svg": svg(), "logo/spruit-wordmark.png": rgba(10, 10, 0),
                 "logo/spruit-wordmark-dark.svg": svg(attrs='id="d"'), "logo/spruit-wordmark-dark.png": rgba(10, 10, 0)}
        self.assertIn("INFO png.base-height", self.out(files, "--no-list"))
        self.assertNotIn("INFO", self.out(files, "--no-list", "--no-info"))

    def test_second_failure_on_a_listed_file_fails(self) -> None:
        known = pathlib.Path(self.tmp.name) / "known.txt"
        known.write_text("name.rule logo/codicil-a.svg: does not start with 'spruit-' (or favicon / "
                         "apple-touch-icon)\n", encoding="utf-8")
        files = {"logo/codicil-a.svg": svg(), "logo/codicil-a-dark.svg": svg(attrs='id="d"')}
        write_tree(self.folder, files)
        code, out = run_main(self.folder, "--no-list", "--known", str(known))
        self.assertEqual(code, 1)
        self.assertIn("KNOWN name.rule logo/codicil-a.svg:", out)
        self.assertIn("FAIL name.rule logo/codicil-a-dark.svg:", out)
        (self.folder / "logo/codicil-a.svg").write_bytes(svg(f'<rect fill="{OFF}"/>'))
        code, out = run_main(self.folder, "--no-list", "--known", str(known))
        self.assertIn("FAIL svg.palette logo/codicil-a.svg:", out)


class FoldCasesTest(unittest.TestCase):
    def test_signature_only_png(self) -> None:
        self.assertEqual(decode_error(SIG), "first chunk is not IHDR")

    def test_adam7_from_the_specification(self) -> None:
        # The seven passes of PNG's Adam7, written out here rather than taken from the decoder.
        passes = [(0, 0, 8, 8), (4, 0, 8, 8), (0, 4, 4, 8), (2, 0, 4, 4), (0, 2, 2, 4), (1, 0, 2, 2), (0, 1, 1, 2)]
        w, h = 9, 9
        raw = b""
        for x0, y0, dx, dy in passes:
            xs = list(range(x0, w, dx))
            for y in range(y0, h, dy):
                if xs:
                    raw += b"\0" + bytes(pixel(x, y, c) for x in xs for c in range(4))
        img = ca.decode_png(png(ihdr(w, h, interlace=1), raw))
        self.assertEqual(img["alpha"], [[pixel(x, y, 3) for x in range(w)] for y in range(h)])

    def test_short_trns(self) -> None:
        cases = [(0, b"\0", b"\0" + bytes([5, 6]), "tRNS has length 1 for colour type 0"),
                 (2, b"\0\1", b"\0" + bytes(6), "tRNS has length 2 for colour type 2")]
        for ctype, trns, raw, want in cases:
            with self.subTest(ctype=ctype):
                self.assertEqual(decode_error(png(ihdr(2, 1, ctype=ctype), raw, chunk(b"tRNS", trns))), want)

    def test_unreadable_size(self) -> None:
        for size, detail in [('width="1.2.3" height="4"', "unreadable width '1.2.3'"),
                             ('width="4" height="4em"', "unreadable height '4em'")]:
            with self.subTest(size=size):
                res, _ = svg_result(svg(size=size))
                self.assertEqual(fails(res), [("svg.parse", "logo/a.svg")])
                self.assertIn(detail, message(res, "svg.parse"))

    def test_svg_size_in_name(self) -> None:
        res = ca.Results()
        ca.check_canvas({"docs-icons/gap-24.svg": (24.0, 24.0), "docs-icons/seam-24.svg": (24.0, 23.0),
                         "social/spruit-a-1200x630.svg": (1200.0, 630.0)}, "spruit", res)
        self.assertEqual(fails(res), [("svg.name-size", "docs-icons/seam-24.svg")])

    def test_url_fallback_colour(self) -> None:
        cases = [(f'<rect fill="url(#g) {OFF}"/>', [("svg.palette", "logo/a.svg")]),
                 ('<rect fill="url(#g) none"/>', []), (f'<rect fill="url(#g) {INK}"/>', [])]
        for body, want in cases:
            with self.subTest(body=body):
                self.assertEqual(fails(svg_result(svg(body))[0]), want)

    def test_clip_path_drawn_through_a_chain(self) -> None:
        body = ('<clipPath id="c"><rect id="r" fill="white"/><use id="u" href="#r"/>'
                '<rect id="s" fill="white"/></clipPath><use href="#u"/>')
        res, _ = svg_result(svg(body))
        self.assertEqual(fails(res), [("svg.palette", "logo/a.svg")])
        root = ca.ET.fromstring(svg(body))
        unpainted = {e.get("id") for e in root.iter() if id(e) in ca.unpainted_elements(root)}
        self.assertEqual(unpainted - {None}, {"c", "s"})

    def test_clip_path_reference_cycle_ends(self) -> None:
        body = '<clipPath id="c"><use id="a" href="#b"/><use id="b" href="#a"/></clipPath><use href="#a"/>'
        res, _ = svg_result(svg(body))
        self.assertEqual(fails(res), [])

    def test_icon_svg_only_under_the_png_spelling(self) -> None:
        names = expected_names() + ["icon/spruit-icon-dark-16.svg"]
        res = ca.Results()
        assets = [n for n in names if n not in ca.INSTALLED_EXTRA]
        ca.check_list(names, assets, "spruit", True, res)
        self.assertEqual(fails(res), [("list.unexpected", "icon/spruit-icon-dark-16.svg")])

    def test_board_number_is_ascii(self) -> None:
        self.assertEqual(ca.board_number("boards/\u0660\u0661-identity.png"), 0)
        self.assertEqual(ca.board_number("boards/00-identity.png"), 3)


# --------------------------------------------------------------------------
# Inputs that must not stop the run, and an instruction before the root


class CrashPointTest(unittest.TestCase):
    def test_unknown_encoding_name_fails_the_file(self) -> None:
        data = b'<?xml version="1.0" encoding="x-nope"?>' + svg()
        res, size = svg_result(data)
        self.assertEqual((fails(res), size), ([("svg.parse", "logo/a.svg")], None))
        self.assertIn("x-nope", message(res, "svg.parse"))

    def test_width_or_height_too_long_to_be_finite_fails_the_file(self) -> None:
        # 401 digits match the number pattern, but float() makes them infinite.
        long = "1" + "0" * 400
        for attr, size, want in (("width", f'width="{long}" height="10"', (None, 10.0)),
                                 ("height", f'width="10" height="{long}"', (10.0, None))):
            with self.subTest(attr=attr):
                res, got = svg_result(svg(size=size))
                self.assertEqual((fails(res), got), ([("svg.parse", "logo/a.svg")], want))
                self.assertIn(f"unreadable {attr}", message(res, "svg.parse"))

    def test_non_finite_viewbox_is_too_large_to_compare(self) -> None:
        for vb in ("0 0 nan 10", "0 0 10 inf", "0 0 1e999 10"):
            for png in ("logo/a.png", "logo/a@2x.png"):
                with self.subTest(viewBox=vb, png=png):
                    _, size = svg_result(svg(size=f'viewBox="{vb}"'))
                    res = ca.Results()
                    ca.check_png_vs_svg({png: (10, 10)}, {"logo/a.svg": size}, "spruit", res)
                    self.assertEqual([p for _, p in fails(res)], [png])

    def test_size_that_overflows_when_doubled(self) -> None:
        for svg_size in ((1.7e308, 5.0), (10.0, 1.7e308)):
            with self.subTest(svg_size=svg_size):
                res = ca.Results()
                ca.check_png_vs_svg({"logo/spruit-wordmark@2x.png": (20, 10)},
                                    {"logo/spruit-wordmark.svg": svg_size}, "spruit", res)
                self.assertEqual(fails(res), [("png.2x-size", "logo/spruit-wordmark@2x.png")])
                self.assertIn("too large to compare", message(res, "png.2x-size"))

    @unittest.skipUnless(hasattr(sys, "set_int_max_str_digits"), "this Python has no limit on int() digits")
    def test_overlong_rgb_number_is_an_unknown_colour(self) -> None:
        # The limit can be configured, so set it: the test must not pass because it is off.
        self.addCleanup(sys.set_int_max_str_digits, sys.get_int_max_str_digits())
        sys.set_int_max_str_digits(4300)
        value = "rgb(" + "1" * 5000 + ", 0, 0)"
        self.assertEqual(ca.norm_colour(value), ("unknown", value))

    def test_rgb_numbers_may_have_leading_zeros(self) -> None:
        cases = {"rgb(0000000255, 0, 0)": ("#FF0000", None), "rgb(0256, 0, 0)": ("unknown", "rgb(0256, 0, 0)"),
                 "rgb(000, 0001, 00)": ("#000100", None),
                 "rgb(\u0662\u0665\u0665, 0, 0)": ("#FF0000", None)}
        for value, want in cases.items():
            with self.subTest(value=value):
                self.assertEqual(ca.norm_colour(value), want)

    def test_long_fallback_chain_is_judged_by_its_last_colour(self) -> None:
        for last in ("#17625A", "#123456"):
            with self.subTest(last=last):
                self.assertEqual(ca.norm_colour("url(#a) " * 3000 + last), (last, None))

    def test_short_paint_fallbacks(self) -> None:
        cases = {"url(#a) url(#b) red": ("unknown", "red"), "url(#a) url(#b)": ("url", "url(#b)"),
                 "url(#a)none": ("keyword", "none"), "URL(#a) #fff": ("#FFFFFF", None),
                 "url(#a": ("url", "url(#a"), "url(#a)\u00a0 #fff": ("#FFFFFF", None),
                 "url(#\u0130) red": ("unknown", "red"), "url(#\u0130) url(#b)": ("url", "url(#b)")}
        for value, want in cases.items():
            with self.subTest(value=value):
                self.assertEqual(ca.norm_colour(value), want)

    def test_processing_instruction_before_the_root_fails(self) -> None:
        data = b'<?xml-stylesheet href="a.css" type="text/css"?>' + svg()
        res, _ = svg_result(data)
        self.assertEqual(fails(res), [("svg.metadata", "logo/a.svg")])
        self.assertIn("processing instruction before the root", message(res, "svg.metadata"))

    def test_xml_declaration_is_not_an_instruction(self) -> None:
        res, size = svg_result(b'<?xml version="1.0" encoding="UTF-8"?>\n' + svg())
        self.assertEqual((fails(res), size), ([], (10.0, 10.0)))


if __name__ == "__main__":
    unittest.main()
