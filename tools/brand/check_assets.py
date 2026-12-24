#!/usr/bin/env python3
"""Check the contents of Spruit's brand assets: names, SVG markup, PNG pixels and pairs.

Usage (paths relative to the repository root):

    python3 -I tools/brand/check_assets.py assets --installed --git
        [--known tools/brand/known-failures.txt] [--name spruit] [--no-list]
        [--no-info] [--census] [--json] [--palette HEX,HEX,...]

The folders, names and palette the checks rely on are described in
assets/README.md. Where a message says "the brand rules", it means the rules in
this script.

The checks on each file are:

  SVG  no <text>, no font family, no embedded or linked image, no script, no
       link outside the file, no editor metadata, no file path; a canvas of the
       size in its name; colours only from the project's palette. The colours
       of a <clipPath>'s contents are not judged, since they are never painted,
       unless a <use> outside every clip path draws them; a <style> element's
       colours are judged wherever it is.
  PNG  exactly the size in its name; logos, symbols and the documentation icons
       transparent at all four corners; social images, banners, icons, the
       documentation site header and the boards opaque.
  Pairs  no file missing from a light and dark pair; no two files that should
       differ are byte-identical.

It also checks the folder's file list against the expected set (as expected_set
lists it), the naming rules (check_name), the canvas sizes, and that no file
carries a link into Figma. A symbolic link, or a file that is not a regular
file, is reported and never opened.

Every failure prints one line starting "FAIL"; questions the brand rules do not
settle print "DOUBT"; facts print "INFO". With --known, a failure listed in that
file prints "KNOWN" instead of "FAIL", and a listed failure that no longer occurs
prints "STALE". The exit status is 1 if anything failed that is not listed, or if
any listed failure is stale; 2 on a usage error; 0 otherwise.

Standard library only. PNG files are decoded in full (zlib and the five PNG
filters, Adam7 included) to read the alpha of the corner pixels.
"""

# Adapted from scripts/check_assets.py in codicil (https://github.com/pcshrosbree/codicil),
# at commit 5592a0fa4ac05fd0b5ee174b443ff469bd04e045.
# Copyright (c) 2026 Peter Shrosbree. Licensed under the MIT License or the Apache License,
# Version 2.0, at your option; copies of both are in this repository, as LICENSE-MIT and
# LICENSE-APACHE. The MIT permission notice in LICENSE-MIT is codicil's, word for word.
#
# Changed for Spruit:
# - the default name and palette are Spruit's, and the messages name no outside standard;
# - boards/, docs-icons/ and docs-site/ are asset folders, each with its own expected list,
#   name rules and corner rule; boards/ and docs-site/ are light only;
# - icon/ may hold an SVG with the same stem as an icon PNG, and every icon PNG is opaque;
# - icon/ holds an icon for each NuGet package, as SVG and PNG, dark only;
# - a board's leading two digits are not read as a size, nor its "dark" as a theme;
# - the colours of a <clipPath>'s contents are not judged against the palette, and a
#   url() paint's fallback colour is;
# - an SVG's canvas is checked against the size in its name, and the docs-site header's
#   at 840x128;
# - a malformed tRNS chunk or SVG size is reported instead of stopping the run;
# - an encoding name Python does not know, a width or height too long to be finite, a
#   size too large to compare, an rgb() number with more digits than Python lets int()
#   convert, and a long chain of url() fallbacks no longer stop the run;
# - a processing instruction before the root is reported, as one inside it is;
# - links and files that are not regular files are refused, and --git lists the files
#   as git does;
# - --known lists the failures that are expected, and the run fails if the list is not
#   exact; --no-info leaves out the INFO lines; --json prints to standard output;
# - run() is split into one function per group of checks.

import argparse
import hashlib
import json
import math
import os
import re
import stat
import struct
import subprocess
import sys
import xml.etree.ElementTree as ET
import zlib

# Spruit's palette, as assets/README.md gives it: Base, Text, Water, Foam, Sandstone and
# its dark-theme twin, Muted and its twin, Line dark, Line light, Surface light. It has no
# pure white.
DEFAULT_PALETTE = ["#F5F4EE", "#102B2C", "#17625A", "#B9E8DB", "#885037", "#E6AD8A",
                   "#4F6260", "#A9C1BC", "#2E4D4C", "#CED8D0", "#E6EEE8"]

# Base heights "as first used". Reported, never failed.
BASE_HEIGHTS = {
    "symbol": 98,
    "wordmark": 72,
    "lockup-horizontal": 76,
    "lockup-stacked": 119,
    "lockup-horizontal-tagline": 100,
}

VARIANTS = ["", "-dark", "-mono-ink", "-mono-white"]
FOLDERS = ["source", "logo", "icon", "social", "readme", "slides", "brand"]
# Spruit's own folders. Their files keep the names they were added with, so the
# name-prefix rule does not apply to them; each folder has its own list below.
EXTRA_FOLDERS = ["boards", "docs-icons", "docs-site"]

# boards/: the design boards, PNG only, light only. The leading two digits and hyphen
# order them.
BOARDS = ["01-identity", "02-color-and-type", "03-documentation-icons",
          "03-integration-icons", "04-applications", "05-brand-icons",
          "06-dark-theme-assets", "07-brand-usage"]
BOARD_RE = re.compile(r"^[0-9]{2}-")

# docs-icons/: the glyphs at 24 px, and the integration icons at eight sizes.
DOCS_GLYPHS = ["archive", "checkpoint", "gap", "group", "live-stream", "merge",
               "partition", "seam", "watermark"]
DOCS_INTEGRATIONS = ["azure-event-hubs", "kafka"]
DOCS_INTEGRATION_SIZES = [16, 24, 32, 64, 128, 192, 256, 512]

# icon/: the NuGet packages with an icon of their own, 128 px, SVG and PNG. A package holds one
# icon, and Spruit's use the dark tile, so these have no light twin.
PACKAGE_ICONS = ["core", "eventhubs", "eventhubs-testing", "coordination-blobs", "fsharp", "fsharp-testing", "reactive", "tool",
                 "trill"]


def package_icon_paths(name):
    """The exact paths of the NuGet packages' icons."""
    return ["icon/%s-icon-%s-128-dark%s" % (name, p, ext)
            for p in PACKAGE_ICONS for ext in (".svg", ".png")]


# docs-site/: the documentation site header, light only, at this size.
DOCS_SITE_HEADER = "docs-site/docs-site-header"
DOCS_SITE_HEADER_SIZE = (840, 128)


# --------------------------------------------------------------------------
# Results


class Results:
    def __init__(self):
        self.items = []  # (kind, check, path, message)

    def add(self, kind, check, path, message):
        self.items.append((kind, check, path, message))

    def fail(self, check, path, message):
        self.add("FAIL", check, path, message)

    def doubt(self, check, path, message):
        self.add("DOUBT", check, path, message)

    def info(self, check, path, message):
        self.add("INFO", check, path, message)

    def failed_paths(self):
        return sorted({p for k, _, p, _ in self.items if k == "FAIL" and p})


# --------------------------------------------------------------------------
# Expected set


def expected_set(name):
    """Return (required, doubtful, allowed).

    required: list of (alternatives, note); a requirement is met when exactly
    one of its alternative relative paths exists.
    doubtful: dict relpath -> reason; such a file is allowed but the brand
    rules do not settle whether it is expected.
    allowed: dict relpath -> the relpath that must be present for it to be allowed;
    such a file may be present and need not be.
    """
    n = name
    req = []
    doubt = {}
    allowed = {}

    def one(path):
        req.append(([path], ""))

    # source/: SVG only, 512 px square canvas.
    for stem in ["symbol", "symbol-tight", "icon", "icon-dark",
                 "symbol-mono-ink", "symbol-mono-white"]:
        one("source/%s-%s.svg" % (n, stem))
    for stem in ["symbol-dark", "symbol-tight-dark"]:
        doubt["source/%s-%s.svg" % (n, stem)] = (
            "every image has a -dark version unless the brand rules say otherwise, "
            "but they list the source/ files by name and name -dark only for the "
            "icon")

    # logo/: colour logos, light and dark; SVG, PNG, @2x PNG.
    for base in ["symbol", "wordmark", "lockup-horizontal", "lockup-stacked",
                 "lockup-horizontal-tagline"]:
        for v in ["", "-dark"]:
            for suffix in [".svg", ".png", "@2x.png"]:
                one("logo/%s-%s%s%s" % (n, base, v, suffix))
    # logo/: one-colour lockups, no -dark.
    for base in ["lockup-horizontal", "lockup-stacked", "lockup-horizontal-tagline"]:
        for v in ["-mono-ink", "-mono-white"]:
            for suffix in [".svg", ".png", "@2x.png"]:
                one("logo/%s-%s%s%s" % (n, base, v, suffix))
    # logo/: the reduced symbol: SVG on 48 px canvas; PNG at 16, 32, 48, 96.
    for v in VARIANTS:
        one("logo/%s-symbol-simple%s.svg" % (n, v))
        for size in [16, 32, 48, 96]:
            # The brand rules do not fix whether the size or the variant comes
            # first.
            req.append(([
                "logo/%s-symbol-simple%s-%d.png" % (n, v, size),
                "logo/%s-symbol-simple-%d%s.png" % (n, size, v),
            ], "order of size and variant not fixed by the brand rules"))

    # icon/: the tile at exact sizes, light and dark (PNG).
    def icon_pair(stem_light, size, prefix):
        for v in ["", "-dark"]:
            if prefix:
                alts = ["icon/%s-%s-%d%s.png" % (n, stem_light, size, v),
                        "icon/%s-%s%s-%d.png" % (n, stem_light, v, size)]
            else:
                alts = ["icon/%s-%d%s.png" % (stem_light, size, v),
                        "icon/%s%s-%d.png" % (stem_light, v, size)]
            req.append((alts, "order of size and variant not fixed by the brand "
                              "rules"))

    for size in [16, 32, 64, 128, 192, 256, 512]:
        icon_pair("icon", size, True)
    icon_pair("favicon", 48, False)
    icon_pair("apple-touch-icon", 180, False)
    icon_pair("maskable", 512, True)
    icon_pair("profile", 1024, True)
    # In Spruit's icon/, each PNG above may have an SVG with the same stem. It is allowed, not
    # required, and only under the name of the PNG that is present.
    for alts, _ in [r for r in req if r[0][0].startswith("icon/")]:
        for alt in alts:
            allowed[alt[:-len(".png")] + ".svg"] = alt

    # icon/: one icon for each NuGet package.
    for path in package_icon_paths(n):
        one(path)

    # social/, readme/, slides/: light and dark, SVG and PNG.
    for folder, stems in [
        ("social", ["github-social-preview-1280x640", "docs-open-graph-1200x630",
                    "link-card-1200x630", "linkedin-cover-1128x191",
                    "social-header-1500x500"]),
        ("readme", ["readme-banner-1280x640"]),
        ("slides", ["slide-title-background-1920x1080",
                    # for a documentation site
                    "slide-content-background-1920x1080"]),
    ]:
        for stem in stems:
            for v in ["", "-dark"]:
                for ext in [".svg", ".png"]:
                    one("%s/%s-%s%s%s" % (folder, n, stem, v, ext))

    # brand/: light only; SVG, PNG and PDF.
    for ext in [".svg", ".png", ".pdf"]:
        one("brand/%s-brand-sheet%s" % (n, ext))

    # for a documentation site: one SVG favicon.
    one("icon/favicon.svg")
    for p in ["icon/favicon-dark.svg", "icon/favicon.png", "icon/favicon-dark.png"]:
        doubt[p] = ("the brand rules ask for one SVG favicon; they do not say "
                    "whether it has a -dark twin or a PNG twin")

    # Spruit's own folders.
    for board in BOARDS:
        one("boards/%s.png" % board)
    for glyph in DOCS_GLYPHS:
        for v in ["", "-dark"]:
            for ext in [".svg", ".png"]:
                one("docs-icons/%s-24%s%s" % (glyph, v, ext))
    for icon in DOCS_INTEGRATIONS:
        for size in DOCS_INTEGRATION_SIZES:
            for v in ["", "-dark"]:
                for ext in [".svg", ".png"]:
                    one("docs-icons/%s-%d%s%s" % (icon, size, v, ext))
    for ext in [".svg", ".png"]:
        one(DOCS_SITE_HEADER + ext)
    return req, doubt, allowed


INSTALLED_EXTRA = ["README.md", "MANIFEST.tsv", "icon/favicon.ico", "icon/favicon-dark.ico"]


# --------------------------------------------------------------------------
# Names

STEM_RE = re.compile(r"^[a-z0-9]+(-[a-z0-9]+)*(@2x)?$")
SIZE_RE = re.compile(r"^(\d+)(?:x(\d+))?$")


def board_number(rel):
    """Return the length of a board's leading number and its hyphen ("01-"), or 0.

    Only a file directly in boards/ has one; there it orders the boards and is
    neither a size nor a leading digit."""
    parts = rel.split("/")
    if len(parts) == 2 and parts[0] == "boards" and BOARD_RE.match(parts[1]):
        return 3
    return 0


def check_name(rel, name, res):
    parts = rel.split("/")
    base = parts[-1]
    folders = FOLDERS + EXTRA_FOLDERS
    if len(parts) != 2 or parts[0] not in folders:
        res.fail("name.folder", rel, "not in one of the asset folders (%s)"
                 % ", ".join(folders))
    if "." not in base:
        res.fail("name.rule", rel, "no file extension")
        return
    stem, ext = base.rsplit(".", 1)
    stem = stem[board_number(rel):]
    problems = []
    if ext not in ("svg", "png", "pdf"):
        problems.append("extension .%s is not svg, png or pdf" % ext)
    if not STEM_RE.match(stem):
        problems.append("not lower case words joined by single hyphens")
    if re.match(r"^\d", stem):
        problems.append("starts with a number")
    if parts[0] not in EXTRA_FOLDERS and not (
            stem.startswith(name + "-") or stem.startswith("favicon-")
            or stem == "favicon" or stem.startswith("apple-touch-icon-")):
        problems.append("does not start with '%s-' (or favicon / apple-touch-icon)" % name)
    if stem.endswith("@2x") and ext != "png":
        problems.append("@2x on a file that is not PNG")
    sizes = [t for t in stem.replace("@2x", "").split("-") if SIZE_RE.match(t)]
    if len(sizes) > 1:
        problems.append("more than one size in the name")
    if sizes and ext == "pdf":
        problems.append("a size in the name of a PDF")
    for p in problems:
        res.fail("name.rule", rel, p)


def name_size(rel):
    """Return (w, h) from the size token in the file name, or None."""
    stem = rel.rsplit("/", 1)[-1].rsplit(".", 1)[0].replace("@2x", "")
    stem = stem[board_number(rel):]
    for tok in stem.split("-"):
        m = SIZE_RE.match(tok)
        if m:
            w = int(m.group(1))
            h = int(m.group(2)) if m.group(2) else w
            return (w, h)
    return None


def variant_of(rel):
    """Split a file into (family key, variant). Variant is '', 'dark',
    'mono-ink' or 'mono-white'."""
    folder, base = rel.rsplit("/", 1) if "/" in rel else ("", rel)
    if folder == "boards":
        return rel, ""  # boards are light only; "dark" in a board's name is its subject
    stem, ext = base.rsplit(".", 1) if "." in base else (base, "")
    two_x = stem.endswith("@2x")
    if two_x:
        stem = stem[:-3]
    toks = stem.split("-")
    variant = ""
    for i in range(len(toks)):
        if toks[i] == "dark":
            variant = "dark"
            toks = toks[:i] + toks[i + 1:]
            break
        if toks[i] == "mono" and i + 1 < len(toks) and toks[i + 1] in ("ink", "white"):
            variant = "mono-" + toks[i + 1]
            toks = toks[:i] + toks[i + 2:]
            break
    key = "%s/%s%s.%s" % (folder, "-".join(toks), "@2x" if two_x else "", ext)
    return key, variant


# --------------------------------------------------------------------------
# PNG decoding


class PNGError(Exception):
    pass


CHANNELS = {0: 1, 2: 3, 3: 1, 4: 2, 6: 4}
ALLOWED_DEPTHS = {0: (1, 2, 4, 8, 16), 2: (8, 16), 3: (1, 2, 4, 8), 4: (8, 16), 6: (8, 16)}
ADAM7 = [(0, 0, 8, 8), (4, 0, 8, 8), (0, 4, 4, 8), (2, 0, 4, 4),
         (0, 2, 2, 4), (1, 0, 2, 2), (0, 1, 1, 2)]


def png_chunks(data):
    if data[:8] != b"\x89PNG\r\n\x1a\n":
        raise PNGError("not a PNG signature")
    pos = 8
    chunks = []
    while pos < len(data):
        if pos + 8 > len(data):
            raise PNGError("truncated chunk header")
        length, ctype = struct.unpack(">I4s", data[pos:pos + 8])
        body = data[pos + 8:pos + 8 + length]
        if len(body) != length or pos + 12 + length > len(data):
            raise PNGError("truncated chunk %r" % ctype)
        crc = struct.unpack(">I", data[pos + 8 + length:pos + 12 + length])[0]
        if zlib.crc32(ctype + body) & 0xFFFFFFFF != crc:
            raise PNGError("bad CRC in chunk %r" % ctype.decode("latin-1"))
        chunks.append((ctype, body))
        pos += 12 + length
        if ctype == b"IEND":
            break
    if not chunks or chunks[0][0] != b"IHDR":
        raise PNGError("first chunk is not IHDR")
    if chunks[-1][0] != b"IEND":
        raise PNGError("no IEND chunk")
    if pos != len(data):
        raise PNGError("%d bytes after IEND" % (len(data) - pos))
    return chunks


def png_header(data):
    """Read only the IHDR: (width, height, depth, colour type, interlace)."""
    chunks = png_chunks(data)
    ihdr = chunks[0][1]
    if len(ihdr) != 13:
        raise PNGError("IHDR has length %d" % len(ihdr))
    w, h, depth, ctype, comp, filt, inter = struct.unpack(">IIBBBBB", ihdr)
    return w, h, depth, ctype, comp, filt, inter, chunks


def unfilter(raw, offset, width, height, bpp_bits, channels):
    """Unfilter one (sub)image; return (rows, new offset)."""
    stride = (width * bpp_bits * channels + 7) // 8
    bpp = max(1, (bpp_bits * channels) // 8)
    prev = bytearray(stride)
    rows = []
    for _ in range(height):
        if offset + 1 + stride > len(raw):
            raise PNGError("image data too short")
        ftype = raw[offset]
        line = bytearray(raw[offset + 1:offset + 1 + stride])
        offset += 1 + stride
        if ftype == 0:
            pass
        elif ftype == 1:
            for i in range(bpp, stride):
                line[i] = (line[i] + line[i - bpp]) & 0xFF
        elif ftype == 2:
            line = bytearray((a + b) & 0xFF for a, b in zip(line, prev))
        elif ftype == 3:
            for i in range(stride):
                left = line[i - bpp] if i >= bpp else 0
                line[i] = (line[i] + ((left + prev[i]) >> 1)) & 0xFF
        elif ftype == 4:
            for i in range(stride):
                a = line[i - bpp] if i >= bpp else 0
                b = prev[i]
                c = prev[i - bpp] if i >= bpp else 0
                p = a + b - c
                pa, pb, pc = abs(p - a), abs(p - b), abs(p - c)
                if pa <= pb and pa <= pc:
                    pr = a
                elif pb <= pc:
                    pr = b
                else:
                    pr = c
                line[i] = (line[i] + pr) & 0xFF
        else:
            raise PNGError("unknown filter type %d" % ftype)
        rows.append(line)
        prev = line
    return rows, offset


def samples(line, width, depth, channels):
    """Return the list of samples of one unfiltered row."""
    if depth == 8:
        return list(line[:width * channels])
    if depth == 16:
        return [(line[i] << 8) | line[i + 1] for i in range(0, width * channels * 2, 2)]
    out = []
    per = 8 // depth
    mask = (1 << depth) - 1
    for i in range(width * channels):
        byte = line[i // per]
        shift = 8 - depth * (i % per + 1)
        out.append((byte >> shift) & mask)
    return out


def decode_png(data):
    """Decode a PNG fully. Returns dict with width, height, max alpha value and
    an alpha(x, y) accessor over the full image, plus text chunks."""
    w, h, depth, ctype, comp, filt, inter, chunks = png_header(data)
    if w == 0 or h == 0:
        raise PNGError("zero width or height")
    if ctype not in CHANNELS or depth not in ALLOWED_DEPTHS[ctype]:
        raise PNGError("invalid colour type %d with bit depth %d" % (ctype, depth))
    if comp != 0 or filt != 0 or inter not in (0, 1):
        raise PNGError("invalid compression, filter or interlace method")
    channels = CHANNELS[ctype]
    plte = None
    trns = None
    idat = []
    texts = []
    for ct, body in chunks:
        if ct == b"PLTE":
            plte = body
        elif ct == b"tRNS":
            trns = body
        elif ct == b"IDAT":
            idat.append(body)
        elif ct in (b"tEXt", b"zTXt", b"iTXt"):
            texts.append((ct.decode(), body))
    if ctype == 3 and plte is None:
        raise PNGError("palette image without PLTE")
    if trns is not None and ctype in (0, 2) and len(trns) != (2 if ctype == 0 else 6):
        raise PNGError("tRNS has length %d for colour type %d" % (len(trns), ctype))
    if not idat:
        raise PNGError("no IDAT")
    try:
        raw = zlib.decompress(b"".join(idat))
    except zlib.error as e:
        raise PNGError("zlib: %s" % e)

    maxval = (1 << depth) - 1
    # alpha plane, as a list of rows of alpha values (scaled to 0..maxa)
    alpha = [None] * h
    if ctype == 3:
        maxa = 255
    else:
        maxa = maxval

    def row_alpha(vals, width):
        if ctype in (4, 6):
            return vals[channels - 1::channels]
        if ctype == 3:
            t = trns or b""
            return [t[i] if i < len(t) else 255 for i in vals]
        if trns is None:
            return [maxa] * width
        if ctype == 0:
            key = struct.unpack(">H", trns[:2])[0]
            return [0 if v == key else maxa for v in vals]
        key = struct.unpack(">HHH", trns[:6])
        return [0 if tuple(vals[i:i + 3]) == key else maxa
                for i in range(0, width * 3, 3)]

    offset = 0
    if inter == 0:
        rows, offset = unfilter(raw, 0, w, h, depth, channels)
        for y, line in enumerate(rows):
            alpha[y] = row_alpha(samples(line, w, depth, channels), w)
    else:
        for y in range(h):
            alpha[y] = [None] * w
        for x0, y0, dx, dy in ADAM7:
            pw = (w - x0 + dx - 1) // dx if w > x0 else 0
            ph = (h - y0 + dy - 1) // dy if h > y0 else 0
            if pw == 0 or ph == 0:
                continue
            rows, offset = unfilter(raw, offset, pw, ph, depth, channels)
            for j, line in enumerate(rows):
                vals = row_alpha(samples(line, pw, depth, channels), pw)
                y = y0 + j * dy
                for i, a in enumerate(vals):
                    alpha[y][x0 + i * dx] = a
    if len(raw) != offset:
        raise PNGError("image data has %d extra bytes" % (len(raw) - offset))
    return {"width": w, "height": h, "maxa": maxa, "alpha": alpha,
            "texts": texts, "ctype": ctype, "depth": depth, "interlace": inter}


def corner_class(rel, name):
    """'transparent', 'opaque' or (None, reason)."""
    folder, base = rel.rsplit("/", 1) if "/" in rel else ("", rel)
    if folder in ("logo", "docs-icons"):
        return "transparent", ""
    if folder in ("social", "readme", "slides", "docs-site", "boards"):
        return "opaque", ""
    if folder == "icon":
        return "opaque", ""  # assets/README.md: every icon has its own opaque tile
    if folder == "brand":
        return None, ("the brand rules give no transparency rule for the brand "
                      "sheet")
    return None, "no transparency rule for this folder"


# --------------------------------------------------------------------------
# SVG checks

SVG_NS = "http://www.w3.org/2000/svg"
XLINK_NS = "http://www.w3.org/1999/xlink"
XML_NS = "http://www.w3.org/XML/1998/namespace"
COLOUR_PROPS = ("fill", "stroke", "stop-color", "flood-color", "lighting-color",
                "color", "solid-color")
NAMED = {"white": "#FFFFFF", "black": "#000000"}
KEYWORDS = {"none", "transparent", "currentcolor", "inherit", "initial", "unset",
            "context-fill", "context-stroke"}
PATH_RE = re.compile(
    r"([A-Za-z]:\\|\\\\[A-Za-z]|file:|/(?:Users|home|data|tmp|var|private)/|~/"
    r"|[\w.-]+\.(png|jpe?g|gif|webp|svg|fig|ai|psd|sketch|ttf|otf|woff2?|pdf)\b)",
    re.I)
URL_RE = re.compile(r"(https?:|ftp:|//[a-z0-9.-]+\.[a-z]{2,})", re.I)


def local(tag):
    return tag.rsplit("}", 1)[-1] if isinstance(tag, str) else ""


def ns_of(tag):
    return tag[1:].split("}", 1)[0] if isinstance(tag, str) and tag.startswith("{") else ""


def norm_colour(value):
    """Return ('#RRGGBB', alpha or None) | ('keyword', v) | ('url', v) |
    ('unknown', v)."""
    v = value.strip()
    lv = v.lower()
    if lv in KEYWORDS:
        return ("keyword", lv)
    if lv.startswith("url("):
        # A paint server may name a fallback colour after the reference; judge that.
        # Each fallback may be another url(), so walk them by index.
        start = 0
        while v[start:start + 4].lower() == "url(":
            close = v.find(")", start)
            after = close + 1 if close >= 0 else len(v)
            while after < len(v) and v[after].isspace():
                after += 1
            if close < 0 or after == len(v):
                return ("url", v[start:])
            start = after
        return norm_colour(v[start:])
    m = re.match(r"^#([0-9a-f]{3,8})$", lv)
    if m and len(m.group(1)) in (3, 4, 6, 8):
        h = m.group(1)
        if len(h) in (3, 4):
            h = "".join(c * 2 for c in h)
        a = None if len(h) == 6 else int(h[6:8], 16)
        return ("#" + h[:6].upper(), a)
    m = re.match(r"^rgba?\(\s*(\d+)\s*[, ]\s*(\d+)\s*[, ]\s*(\d+)\s*(?:[,/]\s*([\d.]+%?))?\s*\)$", lv)
    if m:
        try:
            r, g, b = (int(m.group(i)) for i in (1, 2, 3))
        except ValueError:  # more digits than Python lets int() convert
            r = g = b = None
        if r is not None and max(r, g, b) <= 255:
            return ("#%02X%02X%02X" % (r, g, b), m.group(4))
    if lv in NAMED:
        return (NAMED[lv], None)
    return ("unknown", v)


def css_decls(text):
    for decl in text.split(";"):
        if ":" in decl:
            k, v = decl.split(":", 1)
            yield k.strip().lower(), v.strip()


def unpainted_elements(root):
    """Return the id() of every element inside a <clipPath> that is never painted.

    A clip path uses only the geometry of its contents, so their fill and stroke
    are never drawn. An element that a <use> outside every clip path draws, directly
    or through further <use> elements, is painted there, so it and everything inside
    it are left out of the set. A <style> element is judged wherever it is."""
    by_id = {el.get("id"): el for el in root.iter() if el.get("id")}
    inside = set()
    for clip in root.iter():
        if local(clip.tag) == "clipPath":
            inside.update(id(e) for e in clip.iter())

    def targets(use):
        for aname, aval in use.attrib.items():
            if local(aname) == "href" and aval.startswith("#") and aval[1:] in by_id:
                yield by_id[aval[1:]]

    painted = set()
    queue = [el for el in root.iter() if local(el.tag) == "use" and id(el) not in inside]
    seen = set()
    while queue:
        use = queue.pop()
        if id(use) in seen:
            continue
        seen.add(id(use))
        for target in targets(use):
            for el in target.iter():
                painted.add(id(el))
                if local(el.tag) == "use":
                    queue.append(el)
    return inside - painted


def check_svg(rel, data, palette, res, census):
    text = data.decode("utf-8", errors="replace")
    try:
        parser = ET.XMLParser(target=ET.TreeBuilder(insert_comments=True,
                                                    insert_pis=True))
        root = ET.fromstring(data, parser=parser)
    except ET.ParseError as e:
        res.fail("svg.parse", rel, "not well-formed XML: %s" % e)
        return None
    except LookupError as e:
        res.fail("svg.parse", rel, "declares an encoding Python cannot read: %s" % e)
        return None
    if local(root.tag) != "svg":
        res.fail("svg.parse", rel, "root element is <%s>, not <svg>" % local(root.tag))
        return None

    colours = {}
    clip_colours = {}
    found = {k: [] for k in ("text", "font", "image", "script", "link", "meta", "path")}
    unpainted = unpainted_elements(root)

    def note_colour(prop, value, el=None):
        if el is not None and id(el) in unpainted:
            clip_colours[value.strip()] = clip_colours.get(value.strip(), 0) + 1
            return
        kind = norm_colour(value)
        if kind[0] in ("keyword", "url"):
            return
        label = "unknown:" + value if kind[0] == "unknown" else kind[0]
        entry = colours.setdefault(label, {"count": 0, "props": set(), "alpha": set()})
        entry["count"] += 1
        entry["props"].add(prop)
        if label.startswith("#") and kind[1] is not None:
            entry["alpha"].add(str(kind[1]))

    if "<!DOCTYPE" in text or "<!ENTITY" in text:
        found["meta"].append("DOCTYPE or ENTITY declaration")
    # The tree holds only the root and what is inside it; an instruction before the
    # root, such as an xml-stylesheet, is seen only as a parser event.
    events = ET.XMLPullParser(events=("start", "pi"))
    events.feed(data)
    for event, _ in events.read_events():
        if event == "start":
            break
        found["meta"].append("processing instruction before the root")

    for el in root.iter():
        tag = el.tag
        if tag is ET.Comment:
            found["meta"].append("XML comment: %r" % (el.text or "")[:60])
            continue
        if tag is ET.ProcessingInstruction:
            found["meta"].append("processing instruction")
            continue
        ln = local(tag)
        ns = ns_of(tag)
        if ns not in ("", SVG_NS):
            found["meta"].append("element <%s> in namespace %s" % (ln, ns))
        if ln in ("text", "tspan", "textPath"):
            found["text"].append("<%s>" % ln)
        if ln in ("font", "font-face", "font-face-src", "font-face-uri", "glyph"):
            found["font"].append("<%s>" % ln)
        if ln in ("image", "feImage"):
            found["image"].append("<%s>" % ln)
        if ln in ("script", "handler"):
            found["script"].append("<%s>" % ln)
        if ln in ("a", "foreignObject", "iframe"):
            found["link"].append("<%s>" % ln)
        if ln == "metadata":
            found["meta"].append("<%s>" % ln)
        if ln == "style":
            css = el.text or ""
            if re.search(r"font-family|font\s*:|@font-face", css, re.I):
                found["font"].append("font in <style>")
            if "@import" in css:
                found["link"].append("@import in <style>")
            for m in re.finditer(r"(fill|stroke|stop-color|flood-color|lighting-color|color)\s*:\s*([^;}]+)", css, re.I):
                note_colour(m.group(1).lower(), m.group(2))
            if re.search(r"url\(\s*['\"]?(?!#)", css):
                found["link"].append("url() to a non-local target in <style>")
        for t in (el.text, el.tail):
            if t and t.strip() and ln != "style":
                if PATH_RE.search(t):
                    found["path"].append("text content %r" % t.strip()[:60])
                if URL_RE.search(t):
                    found["link"].append("URL in text content")
        for aname, aval in el.attrib.items():
            an = local(aname)
            ans = ns_of(aname)
            if ans not in ("", SVG_NS, XLINK_NS, XML_NS):
                found["meta"].append("attribute %s in namespace %s" % (an, ans))
            if an.startswith("data-"):
                found["meta"].append("attribute %s" % an)
            if an.lower().startswith("on"):
                found["script"].append("event attribute %s" % an)
            if "javascript:" in aval.lower():
                found["script"].append("javascript: URL")
            if an in ("font-family", "font"):
                found["font"].append("attribute %s=%r" % (an, aval))
            if an == "style":
                for k, v in css_decls(aval):
                    if k in ("font-family", "font"):
                        found["font"].append("style %s" % k)
                    if k in COLOUR_PROPS:
                        note_colour(k, v, el)
                    if re.search(r"url\(\s*['\"]?(?!#)", v):
                        found["link"].append("url() to a non-local target in style")
            if an in COLOUR_PROPS:
                note_colour(an, aval, el)
            if an == "href":
                if aval.startswith("data:"):
                    found["image"].append("embedded data: URI")
                elif not aval.startswith("#"):
                    found["link"].append("href=%r" % aval[:80])
            elif aval.lower().startswith("data:") or "url(data:" in aval.lower():
                found["image"].append("embedded data: URI in %s" % an)
            elif re.search(r"url\(\s*['\"]?(?!#)", aval):
                found["link"].append("url() to a non-local target in %s" % an)
            if an not in ("d", "points", "viewBox", "transform", "href") and \
                    PATH_RE.search(aval):
                found["path"].append("attribute %s=%r" % (an, aval[:60]))
            if an != "href" and URL_RE.search(aval) and not aname.startswith("xmlns"):
                found["link"].append("URL in attribute %s" % an)
    # Namespace declarations are not attributes in ElementTree; read them raw.
    for m in re.finditer(r'xmlns(?::([\w.-]+))?\s*=\s*["\']([^"\']*)["\']', text):
        uri = m.group(2)
        if uri not in (SVG_NS, XLINK_NS):
            found["meta"].append("namespace declaration %s" % uri)
    if re.search(r"figma\.com", text, re.I):
        found["link"].append("the Figma domain")

    checks = [("text", "svg.text", "text element"),
              ("font", "svg.font", "font family"),
              ("image", "svg.image", "embedded or linked image"),
              ("script", "svg.script", "script"),
              ("link", "svg.link", "outside link"),
              ("meta", "svg.metadata", "editor metadata"),
              ("path", "svg.path", "file path")]
    for key, check, label in checks:
        if found[key]:
            uniq = sorted(set(found[key]))
            res.fail(check, rel, "%s: %s" % (label, "; ".join(uniq[:5])
                                             + (" ..." if len(uniq) > 5 else "")))

    pal = {c.upper() for c in palette} if palette is not None else None
    if pal is not None:
        off = sorted(c for c in colours if c not in pal)
        if off:
            res.fail("svg.palette", rel, "colours outside the palette: %s" % ", ".join(off))
    alpha_use = sorted({a for c in colours.values() for a in c["alpha"]})
    opac = re.findall(r'(?:fill-opacity|stroke-opacity|stop-opacity|opacity)\s*[=:]\s*["\']?([\d.]+)', text)
    opac = sorted({o for o in opac if o not in ("1", "1.0")})
    census[rel] = {"colours": {c: {"count": v["count"], "props": sorted(v["props"])}
                               for c, v in sorted(colours.items())},
                   "colour_alpha": alpha_use, "opacity_values": opac,
                   "clip_path_colours": dict(sorted(clip_colours.items()))}

    # canvas
    def num(attr):
        v = root.get(attr)
        if v is None:
            return None
        m = re.match(r"^\s*([0-9]+(?:\.[0-9]*)?|\.[0-9]+)\s*(px)?\s*$", v)
        if not m:
            res.fail("svg.parse", rel, "unreadable %s %r" % (attr, v))
            return None
        value = float(m.group(1))
        if not math.isfinite(value):
            res.fail("svg.parse", rel, "unreadable %s %r" % (attr, v))
            return None
        return value
    w, h = num("width"), num("height")
    vb = root.get("viewBox")
    vbw = vbh = None
    if vb:
        try:
            parts = [float(x) for x in re.split(r"[\s,]+", vb.strip())]
            vbw, vbh = parts[2], parts[3]
        except (ValueError, IndexError):
            res.fail("svg.parse", rel, "unreadable viewBox %r" % vb)
    if w is None:
        w = vbw
    if h is None:
        h = vbh
    return (w, h)


# --------------------------------------------------------------------------
# PDF and any file: links into Figma


def inflate_pdf_streams(data):
    out = []
    for m in re.finditer(rb"stream\r?\n", data):
        start = m.end()
        end = data.find(b"endstream", start)
        if end < 0:
            break
        try:
            out.append(zlib.decompressobj().decompress(data[start:end]))
        except zlib.error:
            pass
    return out


def check_figma_link(rel, data, texts, res):
    blobs = [data] + texts
    if rel.endswith(".pdf"):
        blobs += inflate_pdf_streams(data)
    for b in blobs:
        if re.search(rb"figma\.com", b, re.I):
            res.fail("any.figma-link", rel, "contains a link into Figma")
            return


def png_text_blobs(texts):
    out = []
    for ct, body in texts:
        if ct == "zTXt":
            k, _, rest = body.partition(b"\0")
            try:
                out.append(k + b" " + zlib.decompress(rest[1:]))
            except zlib.error:
                out.append(body)
        elif ct == "iTXt":
            k, _, rest = body.partition(b"\0")
            flag = rest[:1]
            tail = rest[2:].split(b"\0", 2)
            payload = tail[-1] if tail else b""
            if flag == b"\x01":
                try:
                    payload = zlib.decompress(payload)
                except zlib.error:
                    pass
            out.append(k + b" " + payload)
        else:
            out.append(body)
    return out


# --------------------------------------------------------------------------
# Main


def git_listed(folder):
    """The files under FOLDER that git tracks or would add, relative to it, whether or not
    they are on disk. Ignored files are left out, as in the repository's other checks."""
    out = subprocess.run(["git", "ls-files", "-z", "--cached", "--others", "--exclude-standard",
                          "--", "."], cwd=folder, capture_output=True, check=True).stdout
    return sorted(set(n for n in out.decode("utf-8", "surrogateescape").split("\0") if n))


def unusable(folder, rel):
    """Why the file at REL cannot be read as an asset, or None. A symbolic link on its way
    could lead outside the folder, and reading a pipe could wait for ever, so neither is
    opened. Returns "" for a file that is not there."""
    here = folder
    for part in rel.split("/"):
        here = os.path.join(here, part)
        if os.path.islink(here):
            return "is below or is a symbolic link"
    try:
        mode = os.lstat(here).st_mode
    except (FileNotFoundError, NotADirectoryError):
        return ""
    except OSError as e:
        return "cannot be read: %s" % e.strerror
    if not stat.S_ISREG(mode):
        return "is not a regular file"
    return None


def usable_files(folder, use_git):
    """Return (files, refused): the files that can be read, and (path, reason) for each file
    listed that cannot. With use_git, the list comes from git; otherwise from a walk of the
    folder, in which a linked folder is refused rather than followed."""
    refused = []
    if use_git:
        names = git_listed(folder)
    else:
        names = []
        for dirpath, dirnames, filenames in os.walk(folder):
            for d in list(dirnames):
                if os.path.islink(os.path.join(dirpath, d)):
                    dirnames.remove(d)
                    names.append(os.path.relpath(os.path.join(dirpath, d), folder).replace(os.sep, "/"))
            for f in filenames:
                names.append(os.path.relpath(os.path.join(dirpath, f), folder).replace(os.sep, "/"))
    files = []
    for rel in sorted(names):
        why = unusable(folder, rel)
        if why is None:
            files.append(rel)
        elif why:
            refused.append((rel, why))
    return files, refused


def check_list(files, asset_files, name, installed, res):
    """The folder's file list against the expected set."""
    req, doubtful, allowed = expected_set(name)
    present = set(asset_files)
    claimed = set()
    for alts, note in req:
        alts = list(dict.fromkeys(alts))
        hits = [a for a in alts if a in present]
        if not hits:
            res.fail("list.missing", alts[0], "expected file is missing"
                     + (" (also looked for %s)" % ", ".join(alts[1:]) if len(alts) > 1 else ""))
        elif len(hits) > 1:
            res.fail("list.unexpected", hits[1], "duplicate of %s under another name" % hits[0])
        claimed.update(hits)
    for rel in asset_files:
        if rel in claimed or allowed.get(rel) in present:
            continue
        if rel in doubtful:
            res.doubt("list.doubtful", rel, doubtful[rel])
            continue
        res.fail("list.unexpected", rel, "not in the expected set")
    if installed:
        for extra in INSTALLED_EXTRA:
            if extra not in files:
                res.fail("list.missing", extra, "expected in an installed folder")


def check_png(rel, data, name, res):
    """One PNG file: decoding, text chunks, its size, and its corners. Returns
    (width, height), or None if it does not decode."""
    try:
        img = decode_png(data)
    except PNGError as e:
        res.fail("png.decode", rel, str(e))
        return None
    check_figma_link(rel, data, png_text_blobs(img["texts"]), res)
    for blob in png_text_blobs(img["texts"]):
        shown = blob.decode("latin-1")[:80].replace("\0", " ")
        res.info("png.text", rel, "text chunk: %r" % shown)
    w, h = img["width"], img["height"]
    want = name_size(rel)
    if want and (w, h) != want:
        res.fail("png.name-size", rel, "is %dx%d, its name says %dx%d"
                 % (w, h, want[0], want[1]))
    if rel == DOCS_SITE_HEADER + ".png" and (w, h) != DOCS_SITE_HEADER_SIZE:
        res.fail("png.size", rel, "is %dx%d, the documentation site header is %dx%d"
                 % ((w, h) + DOCS_SITE_HEADER_SIZE))
    a = img["alpha"]
    corners = [a[0][0], a[0][w - 1], a[h - 1][0], a[h - 1][w - 1]]
    cls, why = corner_class(rel, name)
    if cls == "transparent":
        bad = [c for c in corners if c != 0]
        if bad:
            res.fail("png.corners", rel, "should be transparent at all four "
                     "corners; corner alphas %s (max %d)" % (corners, img["maxa"]))
    elif cls == "opaque":
        if any(c != img["maxa"] for c in corners):
            res.fail("png.corners", rel, "should be opaque; corner alphas %s "
                     "(max %d)" % (corners, img["maxa"]))
        else:
            low = min(min(r) for r in a)
            if low != img["maxa"]:
                res.fail("png.opaque", rel, "should be opaque; some pixel has "
                         "alpha %d of %d" % (low, img["maxa"]))
    else:
        res.doubt("png.corners", rel, "%s; corner alphas %s (max %d), not "
                  "judged" % (why, corners, img["maxa"]))
    return (w, h)


def check_files(asset_files, blobs, name, palette, res, census):
    """Each file on its own. Returns (svg_sizes, png_sizes)."""
    svg_sizes = {}
    png_sizes = {}
    for rel in asset_files:
        data = blobs[rel]
        if rel.endswith(".svg"):
            size = check_svg(rel, data, palette, res, census)
            if size:
                svg_sizes[rel] = size
            check_figma_link(rel, data, [], res)
        elif rel.endswith(".png"):
            size = check_png(rel, data, name, res)
            if size:
                png_sizes[rel] = size
        elif rel.endswith(".pdf"):
            if not data.startswith(b"%PDF-"):
                res.fail("pdf.header", rel, "does not start with %PDF-")
            check_figma_link(rel, data, [], res)
            res.doubt("pdf.none", rel, "the brand rules have no check for PDF "
                      "files; only the header and links into Figma were checked")
    return svg_sizes, png_sizes


def check_canvas(svg_sizes, name, res):
    """The SVG canvas sizes that the brand rules fix."""
    for rel, (w, h) in sorted(svg_sizes.items()):
        if rel.startswith("source/"):
            if (w, h) != (512, 512):
                res.fail("svg.canvas", rel, "canvas is %sx%s, the brand rules "
                         "say 512 px square" % (w, h))
        if rel.startswith("logo/%s-symbol-simple" % name):
            if (w, h) != (48, 48):
                res.fail("svg.canvas", rel, "canvas is %sx%s, the brand rules "
                         "say a 48 px canvas" % (w, h))
        if rel == DOCS_SITE_HEADER + ".svg" and (w, h) != DOCS_SITE_HEADER_SIZE:
            res.fail("svg.canvas", rel, "canvas is %sx%s, the documentation site "
                     "header is %dx%d" % ((w, h) + DOCS_SITE_HEADER_SIZE))
        want = name_size(rel)
        if want and (w, h) != want:
            res.fail("svg.name-size", rel, "canvas is %sx%s, its name says %dx%d"
                     % (w, h, want[0], want[1]))


def check_png_vs_svg(png_sizes, svg_sizes, name, res):
    """A logo PNG at base size and @2x against its SVG."""
    for rel, (w, h) in sorted(png_sizes.items()):
        if not rel.startswith("logo/") or name_size(rel):
            continue
        two_x = rel.endswith("@2x.png")
        svg = rel[:-len("@2x.png")] + ".svg" if two_x else rel[:-4] + ".svg"
        if svg not in svg_sizes or None in svg_sizes[svg]:
            res.doubt("png.vs-svg", rel, "no readable SVG twin to compare its size with")
            continue
        sw, sh = svg_sizes[svg]
        k = 2 if two_x else 1
        if not (math.isfinite(sw * k) and math.isfinite(sh * k)):
            res.fail("png.2x-size" if two_x else "png.base-size", rel,
                     "its SVG is %gx%g, too large to compare" % (sw, sh))
            continue
        if (w, h) != (round(sw * k), round(sh * k)):
            res.fail("png.2x-size" if two_x else "png.base-size", rel,
                     "is %dx%d; its SVG is %gx%g, so it should be %dx%d"
                     % (w, h, sw, sh, round(sw * k), round(sh * k)))
        if not two_x:
            key, variant = variant_of(rel)
            stem = key.rsplit("/", 1)[-1][len(name) + 1:-4]
            if stem in BASE_HEIGHTS and h != BASE_HEIGHTS[stem]:
                res.info("png.base-height", rel, "height %d; the brand rules' "
                         "base height as first used is %d" % (h, BASE_HEIGHTS[stem]))


def check_pairs(asset_files, blobs, name, res):
    """Light and dark twins, and files that should differ."""
    by_key = {}
    for rel in asset_files:
        key, variant = variant_of(rel)
        by_key.setdefault(key, {})[variant] = rel
    for key, members in sorted(by_key.items()):
        if "dark" in members and "" not in members \
                and members["dark"] not in package_icon_paths(name):
            res.fail("pair.twin", members["dark"], "has no light twin")
        if "" in members and "dark" not in members and not rel_light_only(key, name):
            res.fail("pair.twin", members[""], "has no -dark twin")
        names = sorted(members)
        for i in range(len(names)):
            for j in range(i + 1, len(names)):
                va, vb = names[i], names[j]
                fa, fb = members[va], members[vb]
                if blobs[fa] == blobs[fb]:
                    pair = {va, vb}
                    if pair in ({"", "mono-ink"}, {"dark", "mono-white"}):
                        res.doubt("pair.identical", fa, "byte-identical to %s; the "
                                  "brand rules do not say whether these must "
                                  "differ" % fb)
                    else:
                        msg = "byte-identical to %s, which should differ" % fb
                        res.fail("pair.identical", fa, msg)
                        res.fail("pair.identical", fb, "byte-identical to %s, which "
                                 "should differ" % fa)
    # identical files across families: reported, not failed
    seen = {}
    for rel in asset_files:
        seen.setdefault(hashlib.sha256(blobs[rel]).hexdigest(), []).append(rel)
    for digest, rels in sorted(seen.items()):
        keys = {variant_of(r)[0] for r in rels}
        if len(rels) > 1 and len(keys) > 1:
            res.doubt("pair.identical-other", rels[0], "byte-identical to %s"
                      % ", ".join(rels[1:]))


def run(folder, name, palette, do_list, installed, census_out, use_git=False):
    res = Results()
    files, refused = usable_files(folder, use_git)
    blobs = {}
    for rel in files:
        with open(os.path.join(folder, rel), "rb") as fh:
            blobs[rel] = fh.read()
    for rel, why in refused:
        res.fail("any.unusable", rel, why + "; not read")
    # A refused file still counts in the file list and the name rules; only its contents
    # are not checked.
    names = sorted(files + [rel for rel, _ in refused])
    listed = [f for f in names if not (installed and f in INSTALLED_EXTRA)]
    asset_files = [f for f in files if not (installed and f in INSTALLED_EXTRA)]
    if do_list:
        check_list(names, listed, name, installed, res)
    for rel in listed:
        check_name(rel, name, res)
    census = {}
    svg_sizes, png_sizes = check_files(asset_files, blobs, name, palette, res, census)
    check_canvas(svg_sizes, name, res)
    check_png_vs_svg(png_sizes, svg_sizes, name, res)
    check_pairs(asset_files, blobs, name, res)
    if census_out is not None:
        census_out.update(census)
    return res, files, blobs


def rel_light_only(key, name):
    """Files that have no -dark twin under the brand rules."""
    folder = key.split("/", 1)[0]
    base = key.rsplit("/", 1)[-1]
    if folder in ("brand", "boards", "docs-site"):
        return True
    if folder == "source" and base.startswith(name + "-symbol"):
        return True  # source/ names -dark only for the icon
    if base.startswith("favicon.") or base in ("README.md", "MANIFEST.tsv") \
            or base.endswith(".ico"):
        return True
    return False


KNOWN_RE = re.compile(r"^(\S+) (.+?): (.+)$")


def failure_text(check, path, message):
    """A failure as the check prints it after its kind, and as a known-failures file lists it."""
    return "%s %s: %s" % (check, path, message)


def read_known(path):
    """Return the set of failures that a known-failures file lists.

    Each line is one failure exactly as the check prints it after "FAIL ": the check,
    the path, a colon and the message, such as
    "list.missing icon/favicon.svg: expected file is missing". Blank lines and lines
    starting with "#" are skipped. Raises ValueError for a line of another form, or a
    repeat."""
    known = set()
    with open(path, encoding="utf-8") as fh:
        for number, line in enumerate(fh, 1):
            text = line.strip()
            if not text or text.startswith("#"):
                continue
            if not KNOWN_RE.match(text):
                raise ValueError("%s:%d: expected a check, a path, a colon and the message"
                                 % (path, number))
            if text in known:
                raise ValueError("%s:%d: listed twice" % (path, number))
            known.add(text)
    return known


def apply_known(items, known):
    """Mark the listed failures KNOWN, and add a STALE item for each listed
    failure that did not occur. A failure is listed only if its check, path and
    message all match. Returns the new list of items."""
    out = []
    for kind, check, path, msg in items:
        if kind == "FAIL" and failure_text(check, path, msg) in known:
            kind = "KNOWN"
        out.append((kind, check, path, msg))
    failed = {failure_text(c, p, m) for k, c, p, m in items if k == "FAIL"}
    for text in sorted(known - failed):
        check, path, msg = KNOWN_RE.match(text).groups()
        out.append(("STALE", check, path, "listed as a known failure (%s), but it does "
                    "not fail; remove it from the list" % msg))
    return out


def main(argv):
    ap = argparse.ArgumentParser(description=__doc__.split("\n\n")[0])
    ap.add_argument("folder")
    ap.add_argument("--name", default="spruit")
    ap.add_argument("--palette", help="comma-separated hex colours, each with its "
                    "leading #; default: Spruit's palette")
    ap.add_argument("--known", help="a file listing the failures that are known, one per "
                    "line as the check prints it after FAIL; they print KNOWN and do not "
                    "fail the run")
    ap.add_argument("--no-palette", action="store_true",
                    help="report the colour census but do not judge colours")
    ap.add_argument("--no-list", action="store_true",
                    help="skip the file-list check (missing and unexpected files)")
    ap.add_argument("--installed", action="store_true",
                    help="the folder is an installed assets folder: allow README.md, "
                    "MANIFEST.tsv and the packed favicon .ico files")
    ap.add_argument("--census", action="store_true", help="print each SVG's colours")
    ap.add_argument("--no-info", action="store_true",
                    help="do not print the INFO lines; they are still in --json")
    ap.add_argument("--json", action="store_true",
                    help="print all results as one JSON document, in place of the lines")
    ap.add_argument("--git", action="store_true",
                    help="check only the files that git tracks or would add, as the "
                    "repository's other checks do; the folder must be in a git clone")
    args = ap.parse_args(argv)
    if not os.path.isdir(args.folder):
        print("not a folder: %s" % args.folder, file=sys.stderr)
        return 2
    if args.no_palette:
        palette = None
    elif args.palette:
        palette = [p.strip() for p in args.palette.split(",") if p.strip()]
    else:
        palette = DEFAULT_PALETTE
    try:
        known = read_known(args.known) if args.known else set()
    except (OSError, ValueError) as e:
        print("cannot read the known failures: %s" % e, file=sys.stderr)
        return 2
    census = {}
    try:
        res, files, blobs = run(args.folder, args.name, palette, not args.no_list,
                                args.installed, census, use_git=args.git)
    except (OSError, subprocess.CalledProcessError) as e:
        print("cannot list the files with git: %s" % e, file=sys.stderr)
        return 2
    res.items = apply_known(res.items, known)
    fails = [i for i in res.items if i[0] in ("FAIL", "STALE")]
    failed_files = res.failed_paths()
    if args.json:
        out = {
            "folder": args.folder,
            "files": {r: {"bytes": len(blobs[r]),
                          "sha256": hashlib.sha256(blobs[r]).hexdigest()} for r in files},
            "results": [{"kind": k, "check": c, "path": p, "message": m}
                        for k, c, p, m in res.items],
            "failed_paths": failed_files,
            "census": census,
            "palette": palette,
        }
        print(json.dumps(out, indent=1, sort_keys=True))
        return 1 if fails else 0
    order = {"FAIL": 0, "STALE": 1, "KNOWN": 2, "DOUBT": 3, "INFO": 4}
    for kind, check, path, msg in sorted(res.items, key=lambda t: (order[t[0]], t[2], t[1])):
        if kind == "INFO" and args.no_info:
            continue
        print("%s %s %s: %s" % (kind, check, path, msg))
    if args.census:
        for rel, c in sorted(census.items()):
            cols = ", ".join("%s x%d" % (k, v["count"]) for k, v in c["colours"].items())
            extra = ""
            if c["opacity_values"]:
                extra = "; opacity values %s" % ", ".join(c["opacity_values"])
            if c["clip_path_colours"]:
                extra += "; in a clip path, not judged: %s" % ", ".join(
                    "%s x%d" % kv for kv in c["clip_path_colours"].items())
            print("CENSUS %s: %s%s" % (rel, cols or "(no colours)", extra))

    def count(kind):
        return len([i for i in res.items if i[0] == kind])
    print("SUMMARY files=%d failures=%d failed_paths=%d stale=%d known=%d doubts=%d" % (
        len(files), count("FAIL"), len(failed_files), count("STALE"), count("KNOWN"),
        count("DOUBT")))
    return 1 if fails else 0


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
