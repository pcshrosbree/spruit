#!/usr/bin/env python3
"""Tests for tools/brand/pack_favicon.py. Each case breaks one thing and expects exactly that failure.

Run from the repository root: python3 -I tools/brand/test_pack_favicon.py
"""

from __future__ import annotations

import contextlib
import importlib.util
import io
import os
import pathlib
import shutil
import signal
import struct
import sys
import tempfile
import unittest
import zlib
from typing import Iterator
from unittest import mock

sys.dont_write_bytecode = True  # importing pack_favicon.py must not leave a __pycache__ in the clone
_HERE = pathlib.Path(__file__).resolve().parent
_spec = importlib.util.spec_from_file_location("pack_favicon", _HERE / "pack_favicon.py")
assert _spec is not None and _spec.loader is not None
pf = importlib.util.module_from_spec(_spec)
_spec.loader.exec_module(pf)

ASSETS = _HERE.parent.parent / "assets"
LIGHT = ["icon/spruit-icon-16.png", "icon/spruit-icon-32.png", "icon/favicon-48.png"]
DARK = ["icon/spruit-icon-16-dark.png", "icon/spruit-icon-32-dark.png", "icon/favicon-48-dark.png"]


def chunk(kind: bytes, body: bytes) -> bytes:
    return struct.pack(">I", len(body)) + kind + body + struct.pack(">I", zlib.crc32(kind + body) & 0xFFFFFFFF)


def png(w: int, h: int, ctype: int = 6, depth: int = 8, tag: int = 0) -> bytes:
    """A PNG whose IHDR says w x h; the pixel data is not needed, as the packer never decodes it.
    tag makes two PNGs of one size differ."""
    ihdr = struct.pack(">IIBBBBB", w, h, depth, ctype, 0, 0, 0)
    return pf.PNG_SIG + chunk(b"IHDR", ihdr) + chunk(b"tEXt", b"t\0" + bytes([tag])) + chunk(b"IEND", b"")


class PackFolder(unittest.TestCase):
    """A folder holding the six source PNGs; no cases of its own."""

    def setUp(self) -> None:
        self.tmp = tempfile.TemporaryDirectory()
        self.assets = pathlib.Path(self.tmp.name) / "assets"
        (self.assets / "icon").mkdir(parents=True)
        for tag, rel in enumerate(LIGHT + DARK):
            size = int(rel.split("-")[-1].split(".")[0]) if "dark" not in rel else int(rel.split("-")[-2])
            (self.assets / rel).write_bytes(png(size, size, tag=tag))

    def tearDown(self) -> None:
        self.tmp.cleanup()

    def main(self, *args: str) -> tuple[int, str]:
        out = io.StringIO()
        with contextlib.redirect_stdout(out):
            code = pf.main([str(self.assets), *args])
        return code, out.getvalue()

    def ico(self, rel: str) -> bytes:
        return (self.assets / rel).read_bytes()


class PackTest(PackFolder):
    def test_pack(self) -> None:
        code, out = self.main()
        self.assertEqual(code, 0, out)
        for ico, srcs in [("icon/favicon.ico", LIGHT), ("icon/favicon-dark.ico", DARK)]:
            with self.subTest(ico=ico):
                images = pf.read_ico(self.ico(ico))
                self.assertEqual([b for _, _, b in images], [(self.assets / s).read_bytes() for s in srcs])
                self.assertEqual([(w, h) for w, h, _ in images], [(16, 16), (32, 32), (48, 48)])
                self.assertIn("OK %s:" % ico, out)

    def test_check_passes_on_a_packed_folder(self) -> None:
        self.main()
        before = {p: self.ico(p) for p in ("icon/favicon.ico", "icon/favicon-dark.ico")}
        self.assertEqual(self.main("--check")[0], 0)
        self.assertEqual({p: self.ico(p) for p in before}, before)

    def test_check_writes_nothing(self) -> None:
        code, out = self.main("--check")
        self.assertEqual(code, 1)
        self.assertFalse((self.assets / "icon/favicon.ico").exists())
        self.assertIn("FAIL icon/favicon.ico: cannot be read", out)

    def test_check_finds_a_changed_ico(self) -> None:
        self.main()
        data = bytearray(self.ico("icon/favicon-dark.ico"))
        data[-1] ^= 1
        (self.assets / "icon/favicon-dark.ico").write_bytes(bytes(data))
        code, out = self.main("--check")
        self.assertEqual(code, 1)
        self.assertIn("FAIL icon/favicon-dark.ico: differs from the packed", out)
        self.assertIn("OK icon/favicon.ico:", out)

    def test_missing_source(self) -> None:
        (self.assets / DARK[1]).unlink()
        code, out = self.main()
        self.assertEqual(code, 1)
        self.assertIn("FAIL icon/favicon-dark.ico: missing source %s" % DARK[1], out)
        self.assertFalse((self.assets / "icon/favicon-dark.ico").exists())

    def test_wrong_size(self) -> None:
        (self.assets / LIGHT[2]).write_bytes(png(48, 47))
        code, out = self.main()
        self.assertEqual(code, 1)
        self.assertIn("FAIL icon/favicon.ico: icon/favicon-48.png is 48x47, not 48x48", out)
        self.assertFalse((self.assets / "icon/favicon.ico").exists())

    def test_name(self) -> None:
        for rel in LIGHT + DARK:
            src = self.assets / rel
            src.rename(src.with_name(src.name.replace("spruit-", "other-")))
        self.assertEqual(self.main()[0], 1)
        self.assertEqual(self.main("--name", "other")[0], 0)

    def test_read_back_finds_a_changed_image(self) -> None:
        build = pf.build_ico

        def corrupt(images: list[bytes]) -> bytes:
            data = bytearray(build(images))
            data[-1] ^= 1
            return bytes(data)

        with mock.patch.object(pf, "build_ico", corrupt):
            code, out = self.main()
        self.assertEqual(code, 1)
        self.assertIn("FAIL icon/favicon.ico: embedded image differs from icon/favicon-48.png", out)

    def test_read_back_finds_a_wrong_directory_size(self) -> None:
        build = pf.build_ico

        def wrong_width(images: list[bytes]) -> bytes:
            data = bytearray(build(images))
            data[6] = 17  # the first entry's width byte
            return bytes(data)

        with mock.patch.object(pf, "build_ico", wrong_width):
            code, out = self.main()
        self.assertEqual(code, 1)
        self.assertIn("FAIL icon/favicon.ico: directory size 17x16 disagrees with icon/spruit-icon-16.png", out)

    def test_read_back_finds_a_missing_image(self) -> None:
        build = pf.build_ico

        def two_entries(images: list[bytes]) -> bytes:
            data = build(images)
            return struct.pack("<HHH", 0, 1, 2) + data[6:]

        with mock.patch.object(pf, "build_ico", two_entries):
            code, out = self.main()
        self.assertEqual(code, 1)
        self.assertNotIn("OK icon/favicon.ico", out)
        self.assertIn("FAIL icon/favicon.ico: holds 2 images, not 3", out)

    def test_spruit_icos_are_packed(self) -> None:
        for name in LIGHT + DARK + ["icon/favicon.ico", "icon/favicon-dark.ico"]:
            dst = self.assets / name
            shutil.copyfile(ASSETS / name, dst)
        code, out = self.main("--check")
        self.assertEqual(code, 0, out)


class CheckWritesNothingTest(PackFolder):
    """--check writes neither output, whatever it finds."""

    def stamp(self) -> dict[str, tuple[bytes, int]]:
        out = {}
        for rel in ("icon/favicon.ico", "icon/favicon-dark.ico"):
            path = self.assets / rel
            if path.exists():
                out[rel] = (path.read_bytes(), path.stat().st_mtime_ns)
        return out

    def packed(self) -> None:
        self.main()
        for rel in ("icon/favicon.ico", "icon/favicon-dark.ico"):
            os.utime(self.assets / rel, ns=(10**9, 10**9))  # a rewrite would change this

    def test_no_write_when_both_match(self) -> None:
        self.packed()
        before = self.stamp()
        self.assertEqual(self.main("--check")[0], 0)
        self.assertEqual(self.stamp(), before)

    def test_no_write_when_one_differs(self) -> None:
        self.packed()
        data = bytearray(self.ico("icon/favicon-dark.ico"))
        data[-1] ^= 1
        (self.assets / "icon/favicon-dark.ico").write_bytes(bytes(data))
        os.utime(self.assets / "icon/favicon-dark.ico", ns=(10**9, 10**9))
        before = self.stamp()
        self.assertEqual(self.main("--check")[0], 1)
        self.assertEqual(self.stamp(), before)

    def test_one_output_missing(self) -> None:
        for gone, kept in [("icon/favicon.ico", "icon/favicon-dark.ico"),
                           ("icon/favicon-dark.ico", "icon/favicon.ico")]:
            with self.subTest(gone=gone):
                self.packed()
                (self.assets / gone).unlink()
                code, out = self.main("--check")
                self.assertEqual(code, 1)
                self.assertIn("FAIL %s: cannot be read" % gone, out)
                self.assertIn("OK %s:" % kept, out)
                self.assertFalse((self.assets / gone).exists())

    def test_directory_only_difference(self) -> None:
        self.packed()
        data = bytearray(self.ico("icon/favicon.ico"))
        data[6 + 6] ^= 1  # the first entry's bits per pixel; the images are unchanged
        (self.assets / "icon/favicon.ico").write_bytes(bytes(data))
        self.assertEqual([b for _, _, b in pf.read_ico(bytes(data))],
                         [(self.assets / s).read_bytes() for s in LIGHT])
        code, out = self.main("--check")
        self.assertEqual(code, 1)
        self.assertIn("FAIL icon/favicon.ico: differs from the packed", out)


class BadInputTest(PackFolder):
    def test_malformed_source_stops_only_its_ico(self) -> None:
        (self.assets / LIGHT[2]).write_bytes(pf.PNG_SIG + b"\0\0\0\rIHDR")
        code, out = self.main()
        self.assertEqual(code, 1)
        self.assertIn("FAIL icon/favicon.ico: not a PNG with IHDR first", out)
        self.assertIn("OK icon/favicon-dark.ico:", out)

    def test_bad_colour_type(self) -> None:
        (self.assets / LIGHT[0]).write_bytes(png(16, 16, ctype=5))
        code, out = self.main()
        self.assertEqual(code, 1)
        self.assertIn("FAIL icon/favicon.ico: colour type 5 is not a PNG colour type", out)

    def test_output_that_cannot_be_written(self) -> None:
        (self.assets / "icon/favicon.ico").mkdir()
        code, out = self.main()
        self.assertEqual(code, 1)
        self.assertTrue(any(line.startswith("FAIL icon/favicon.ico: ") for line in out.splitlines()), out)
        self.assertIn("OK icon/favicon-dark.ico:", out)

    def test_truncated_ico_in_check(self) -> None:
        self.main()
        (self.assets / "icon/favicon.ico").write_bytes(b"\0\0\1\0\3\0")
        with mock.patch.object(pf, "build_ico", return_value=b"\0\0\1\0\3\0"):
            code, out = self.main("--check")
        self.assertEqual(code, 1)
        self.assertIn("FAIL icon/favicon.ico: ", out)


class FormatTest(unittest.TestCase):
    def test_png_info(self) -> None:
        for ctype, bpp in [(0, 8), (2, 24), (3, 8), (4, 16), (6, 32)]:
            with self.subTest(ctype=ctype):
                self.assertEqual(pf.png_info(png(5, 7, ctype=ctype)), (5, 7, bpp))
        self.assertEqual(pf.png_info(png(5, 7, ctype=6, depth=16)), (5, 7, 64))

    def test_png_info_rejects(self) -> None:
        good = png(1, 1)
        for data in [b"x" + good[1:], good[:12] + b"tEXt" + good[16:]]:
            with self.subTest(data=data[:16]), self.assertRaises(ValueError):
                pf.png_info(data)

    def test_layout(self) -> None:
        images = [png(16, 16), png(256, 256, tag=1)]
        ico = pf.build_ico(images)
        self.assertEqual(struct.unpack("<HHH", ico[:6]), (0, 1, 2))
        first = struct.unpack("<BBBBHHII", ico[6:22])
        second = struct.unpack("<BBBBHHII", ico[22:38])
        self.assertEqual(first, (16, 16, 0, 0, 1, 32, len(images[0]), 38))
        self.assertEqual(second, (0, 0, 0, 0, 1, 32, len(images[1]), 38 + len(images[0])))
        self.assertEqual(ico[38:], images[0] + images[1])
        self.assertEqual(pf.read_ico(ico), [(16, 16, images[0]), (256, 256, images[1])])

    def test_too_large(self) -> None:
        with self.assertRaises(ValueError):
            pf.build_ico([png(257, 16)])
        with self.assertRaises(ValueError):
            pf.build_ico([png(16, 257)])

    def test_read_ico_rejects(self) -> None:
        for header in [struct.pack("<HHH", 1, 1, 0), struct.pack("<HHH", 0, 2, 0)]:
            with self.subTest(header=header), self.assertRaises(ValueError):
                pf.read_ico(header)


# --------------------------------------------------------------------------
# Links and files that are not regular files


def can_link() -> bool:
    with tempfile.TemporaryDirectory() as d:
        try:
            (pathlib.Path(d) / "l").symlink_to(pathlib.Path(d) / "t")
        except (OSError, NotImplementedError):
            return False
    return True


LINKS = can_link()
CAN_FIFO = hasattr(os, "mkfifo") and hasattr(signal, "SIGALRM")


@contextlib.contextmanager
def deadline(seconds: int) -> Iterator[None]:
    """Fail, rather than wait for ever, if the body blocks (opening a named pipe)."""
    def expired(signum: int, frame: object) -> None:
        raise TimeoutError("the packer blocked")

    old = signal.signal(signal.SIGALRM, expired)
    signal.alarm(seconds)
    try:
        yield
    finally:
        signal.alarm(0)
        signal.signal(signal.SIGALRM, old)


class RefusedFileTest(PackFolder):
    @unittest.skipUnless(LINKS, "this system cannot make symbolic links")
    def test_linked_source_is_refused(self) -> None:
        outside = pathlib.Path(self.tmp.name) / "outside.png"
        outside.write_bytes((self.assets / LIGHT[0]).read_bytes())
        (self.assets / LIGHT[0]).unlink()
        (self.assets / LIGHT[0]).symlink_to(outside)
        code, out = self.main()
        self.assertEqual(code, 1)
        self.assertIn("FAIL icon/favicon.ico: icon/spruit-icon-16.png is a link or not a regular file; not packed",
                      out)
        self.assertFalse((self.assets / "icon/favicon.ico").exists())
        self.assertIn("OK icon/favicon-dark.ico:", out)

    @unittest.skipUnless(LINKS, "this system cannot make symbolic links")
    def test_linked_output_is_refused(self) -> None:
        outside = pathlib.Path(self.tmp.name) / "outside.ico"
        outside.write_bytes(b"not an icon")
        (self.assets / "icon/favicon.ico").symlink_to(outside)
        code, out = self.main()
        self.assertEqual(code, 1)
        self.assertIn("FAIL icon/favicon.ico: icon/favicon.ico is a link or not a regular file; not packed", out)
        self.assertEqual(outside.read_bytes(), b"not an icon")
        self.assertIn("OK icon/favicon-dark.ico:", out)

    def test_directory_output_is_refused(self) -> None:
        # Needs neither links nor named pipes, so it runs on every system.
        (self.assets / "icon/favicon.ico").mkdir()
        for args in ((), ("--check",)):
            with self.subTest(args=args):
                _, out = self.main(*args)
                self.assertIn("FAIL icon/favicon.ico: icon/favicon.ico is a link or not a regular file; not packed",
                              out)

    @unittest.skipUnless(CAN_FIFO, "this system has no named pipes or no SIGALRM")
    def test_named_pipe_output_is_refused_in_check(self) -> None:
        self.main()
        (self.assets / "icon/favicon.ico").unlink()
        os.mkfifo(self.assets / "icon/favicon.ico")
        with deadline(5):
            code, out = self.main("--check")
        self.assertEqual(code, 1)
        self.assertIn("FAIL icon/favicon.ico: icon/favicon.ico is a link or not a regular file; not packed", out)
        self.assertIn("OK icon/favicon-dark.ico:", out)


if __name__ == "__main__":
    unittest.main()
