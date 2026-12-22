#!/usr/bin/env python3
"""Pack favicon.ico and favicon-dark.ico from the exported PNG files.

Usage (paths relative to the repository root):

    python3 -I tools/brand/pack_favicon.py [ASSETS_FOLDER] [--name spruit] [--check]

ASSETS_FOLDER defaults to "assets". Each .ico is a PNG-in-ICO container holding,
in this order, the 16, 32 and 48 px PNG files exactly as exported:

    favicon.ico       icon/NAME-icon-16.png       icon/NAME-icon-32.png       icon/favicon-48.png
    favicon-dark.ico  icon/NAME-icon-16-dark.png  icon/NAME-icon-32-dark.png  icon/favicon-48-dark.png

The PNG bytes are copied, never decoded or re-encoded. The output depends only
on the input bytes, so it is deterministic. After writing, the script reads
each .ico back and checks that every embedded image equals its source PNG byte
for byte. With --check, it writes nothing: it packs each .ico in memory and
fails if the file in the folder differs from it by a byte. Exit status 1 on any
failure.

Standard library only.
"""

# Adapted from scripts/pack_favicon.py in codicil (https://github.com/pcshrosbree/codicil),
# at commit 5592a0fa4ac05fd0b5ee174b443ff469bd04e045.
# Copyright (c) 2026 Peter Shrosbree. Licensed under the MIT License or the Apache License,
# Version 2.0, at your option; copies of both are in this repository, as LICENSE-MIT and
# LICENSE-APACHE. The MIT permission notice in LICENSE-MIT is codicil's, word for word.
#
# Changed for Spruit: the default name is spruit; --check compares the packed bytes with
# the .ico files in the folder instead of writing them; each .ico is packed by pack_one(),
# and a source or an output that cannot be read, written or parsed is reported for that
# .ico without stopping the other; a source or an output that is a symbolic link or not a
# regular file is refused.

import argparse
import stat
import struct
import sys
import os

PNG_SIG = b"\x89PNG\r\n\x1a\n"


def png_info(data):
    """Return (width, height, bits per pixel) from the IHDR of a PNG."""
    if data[:8] != PNG_SIG or data[12:16] != b"IHDR" or len(data) < 26:
        raise ValueError("not a PNG with IHDR first")
    w, h, depth, ctype = struct.unpack(">IIBB", data[16:26])
    channels = {0: 1, 2: 3, 3: 1, 4: 2, 6: 4}.get(ctype)
    if channels is None:
        raise ValueError("colour type %d is not a PNG colour type" % ctype)
    return w, h, depth * channels


def build_ico(images):
    """images: list of PNG byte strings. Returns the ICO bytes."""
    count = len(images)
    header = struct.pack("<HHH", 0, 1, count)
    entries = b""
    body = b""
    offset = 6 + 16 * count
    for data in images:
        w, h, bpp = png_info(data)
        if w > 256 or h > 256:
            raise ValueError("image larger than 256 px")
        entries += struct.pack("<BBBBHHII", w % 256, h % 256, 0, 0, 1, bpp,
                               len(data), offset)
        body += data
        offset += len(data)
    return header + entries + body


def read_ico(data):
    """Return the list of embedded images as (width, height, bytes)."""
    reserved, kind, count = struct.unpack("<HHH", data[:6])
    if reserved != 0 or kind != 1:
        raise ValueError("not an ICO header")
    out = []
    for i in range(count):
        w, h, _, _, _, _, size, off = struct.unpack(
            "<BBBBHHII", data[6 + 16 * i:6 + 16 * (i + 1)])
        out.append((w or 256, h or 256, data[off:off + size]))
    return out


def pack_one(assets, out_rel, srcs, check):
    """Pack, or with check compare, one .ico from its three sources. Returns 0 or 1.
    Raises OSError, ValueError or struct.error for a file that cannot be read or
    written, or a source that is not a PNG."""
    images = []
    missing = [s for s in srcs if not os.path.isfile(os.path.join(assets, s))]
    if missing:
        print("FAIL %s: missing source %s; not packed" % (out_rel, ", ".join(missing)))
        return 1
    for rel in srcs + [out_rel]:
        try:
            mode = os.lstat(os.path.join(assets, rel)).st_mode
        except FileNotFoundError:
            continue  # only an output can be missing here; packing creates it
        if not stat.S_ISREG(mode):
            print("FAIL %s: %s is a link or not a regular file; not packed" % (out_rel, rel))
            return 1
    for s, want in zip(srcs, (16, 32, 48)):
        with open(os.path.join(assets, s), "rb") as fh:
            data = fh.read()
        w, h, _ = png_info(data)
        if (w, h) != (want, want):
            print("FAIL %s: %s is %dx%d, not %dx%d" % (out_rel, s, w, h, want, want))
            return 1
        images.append(data)
    ico = build_ico(images)
    out_path = os.path.join(assets, out_rel)
    if check:
        try:
            with open(out_path, "rb") as fh:
                back = fh.read()
        except OSError as e:
            print("FAIL %s: cannot be read: %s" % (out_rel, e.strerror))
            return 1
        if back != ico:
            print("FAIL %s: differs from the packed %s; run "
                  "tools/brand/pack_favicon.py to pack it again"
                  % (out_rel, ", ".join(srcs)))
            return 1
    else:
        with open(out_path, "wb") as fh:
            fh.write(ico)
        with open(out_path, "rb") as fh:
            back = fh.read()
    embedded = read_ico(back)
    status = 0
    if len(embedded) != len(images):
        print("FAIL %s: holds %d images, not %d" % (out_rel, len(embedded), len(images)))
        status = 1
    for (w, h, blob), src, data in zip(embedded, srcs, images):
        if blob != data:
            print("FAIL %s: embedded image differs from %s" % (out_rel, src))
            status = 1
        elif (w, h) != png_info(data)[:2]:
            print("FAIL %s: directory size %dx%d disagrees with %s" % (out_rel, w, h, src))
            status = 1
    if status == 0:
        print("OK %s: %d bytes; %s embedded byte for byte"
              % (out_rel, len(back), ", ".join(srcs)))
    return status


def main(argv):
    ap = argparse.ArgumentParser(description="Pack favicon.ico and favicon-dark.ico.")
    ap.add_argument("assets", nargs="?", default="assets")
    ap.add_argument("--name", default="spruit")
    ap.add_argument("--check", action="store_true",
                    help="write nothing; fail if a .ico differs from what would be packed")
    args = ap.parse_args(argv)
    n = args.name
    sets = [
        ("icon/favicon.ico", ["icon/%s-icon-16.png" % n, "icon/%s-icon-32.png" % n,
                              "icon/favicon-48.png"]),
        ("icon/favicon-dark.ico", ["icon/%s-icon-16-dark.png" % n,
                                   "icon/%s-icon-32-dark.png" % n,
                                   "icon/favicon-48-dark.png"]),
    ]
    status = 0
    for out_rel, srcs in sets:
        try:
            status |= pack_one(args.assets, out_rel, srcs, args.check)
        except (OSError, ValueError, struct.error) as e:
            print("FAIL %s: %s" % (out_rel, getattr(e, "strerror", None) or e))
            status = 1
    return status


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
