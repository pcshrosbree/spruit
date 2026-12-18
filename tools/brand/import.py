#!/usr/bin/env python3
"""Import Spruit brand assets exported from the design file into docs/brand.

Usage:
    python3 tools/brand/import.py EXPORT_DIR [--check]

EXPORT_DIR is the folder of files exported from the design tool, with the export names the
design file gives them (for example "Horizontal lockup.svg"). Each known file is copied byte
for byte to its place under docs/brand with a plain ASCII name, so that the names work in URLs,
package manifests and Markdown links. The mapping below is the single record of which export
becomes which file.

--check copies nothing. It reports files that are missing from docs/brand or differ from the
export, and exits 1 if there are any.

Files in EXPORT_DIR that the mapping does not know are listed, not copied: add them to the
mapping first. Files byte-identical to another mapped export are recorded in DUPLICATES and
stored once.

Symbolic links are refused on both sides: EXPORT_DIR itself or an entry directly in it that is
a link, and a mapped destination under docs/brand that is a link or lies under one. Any of them
stops the import before a file is copied, and --check never reads a refused destination. The
folders above EXPORT_DIR, and paths the mapping does not name, are not checked. The checks run
before the copying, so the export folder and the repository must not change while it runs.
"""

from __future__ import annotations

import argparse
import hashlib
import pathlib
import shutil
import sys

ROOT = pathlib.Path(__file__).resolve().parents[2]
BRAND = ROOT / "docs" / "brand"

GLYPHS = ["archive", "checkpoint", "gap", "group", "live-stream", "merge", "partition", "seam", "watermark"]
GLYPH_EXPORT = {g: g.replace("-", " ").capitalize() for g in GLYPHS}

MAPPING: dict[str, str] = {
    # Logo, light theme
    "Horizontal lockup.png": "logo/lockup-horizontal.png",
    "Horizontal lockup.svg": "logo/lockup-horizontal.svg",
    "lockup-stacked-light.png": "logo/lockup-stacked.png",
    "lockup-stacked-light.svg": "logo/lockup-stacked.svg",
    "Wordmark · spruit.png": "logo/wordmark.png",
    "Wordmark · spruit.svg": "logo/wordmark.svg",
    "Confluence mark.png": "logo/confluence-mark.png",
    "Confluence mark.svg": "logo/confluence-mark.svg",
    # Logo, dark theme
    "spruit-horizontal-dark.png": "logo/lockup-horizontal-dark.png",
    "spruit-horizontal-dark.svg": "logo/lockup-horizontal-dark.svg",
    "Stacked lockup.png": "logo/lockup-stacked-dark.png",
    "Stacked lockup.svg": "logo/lockup-stacked-dark.svg",
    "spruit-wordmark-dark.png": "logo/wordmark-dark.png",
    "spruit-wordmark-dark.svg": "logo/wordmark-dark.svg",
    "spruit-confluence-mark-dark.png": "logo/confluence-mark-dark.png",
    "spruit-confluence-mark-dark.svg": "logo/confluence-mark-dark.svg",
    # Documentation site and social preview
    "Docs site header.png": "docs-site/docs-site-header.png",
    "Docs site header.svg": "docs-site/docs-site-header.svg",
    "GitHub social preview · 1280 × 640.png": "social/github-social-preview-1280x640.png",
    "GitHub social preview · 1280 × 640.svg": "social/github-social-preview-1280x640.svg",
    # Presentation boards (PNG only; the SVG boards are not needed in the repository)
    "01 · Spruit identity.png": "boards/01-identity.png",
    "02 · Color and type.png": "boards/02-color-and-type.png",
    "03 · Documentation icons.png": "boards/03-documentation-icons.png",
    "Documentation icons · Integrations.png": "boards/03-integration-icons.png",
    "04 · Applications.png": "boards/04-applications.png",
    "05 · Spruit brand icons.png": "boards/05-brand-icons.png",
    "06 · Dark-theme assets.png": "boards/06-dark-theme-assets.png",
    "07 · Brand usage.png": "boards/07-brand-usage.png",
}
for glyph, export in GLYPH_EXPORT.items():
    for ext in ("png", "svg"):
        MAPPING[f"{export} · 24px.{ext}"] = f"docs-icons/{glyph}-24.{ext}"
        MAPPING[f"spruit-{glyph}-dark.{ext}"] = f"docs-icons/{glyph}-24-dark.{ext}"
for size in (16, 32, 64, 128, 192, 256, 512):
    for ext in ("png", "svg"):
        MAPPING[f"spruit-icon-{size}.{ext}"] = f"icon/spruit-icon-{size}.{ext}"
# Integration pictograms (source systems), exported at eight sizes in each theme.
for integration in ("azure-event-hubs", "kafka"):
    for size in (16, 24, 32, 64, 128, 192, 256, 512):
        for ext in ("png", "svg"):
            MAPPING[f"spruit-{integration}-light-{size}px.{ext}"] = f"docs-icons/{integration}-{size}.{ext}"
            MAPPING[f"spruit-{integration}-dark-{size}px.{ext}"] = f"docs-icons/{integration}-{size}-dark.{ext}"

# Exports byte-identical to a mapped export; stored once, under the mapped name.
DUPLICATES = {
    "Favicon · 16 × 16.png": "spruit-icon-16.png",
    "Favicon · 16 × 16.svg": "spruit-icon-16.svg",
    "Package icon · 128 × 128.png": "spruit-icon-128.png",
    "Package icon · 128 × 128.svg": "spruit-icon-128.svg",
}
# Exports deliberately not stored in the repository.
IGNORED = {
    "01 · Spruit identity.svg",
    "02 · Color and type.svg",
    "03 · Documentation icons.svg",
    "Documentation icons · Integrations.svg",
    "04 · Applications.svg",
    "05 · Spruit brand icons.svg",
    "06 · Dark-theme assets.svg",
    "07 · Brand usage.svg",
    # First export of the integration icons: 52 px preview tiles with a filled background,
    # superseded by the spruit-<integration>-<theme>-<size>px files.
    "EH Light export preview.png",
    "EH Light export preview.svg",
    "EH Dark export preview.png",
    "EH Dark export preview.svg",
    "Kafka - Light export preview.png",
    "Kafka - Light export preview.svg",
    "Kafka - Dark export preview.png",
    "Kafka - Dark export preview.svg",
}


def sha256(path: pathlib.Path) -> str:
    return hashlib.sha256(path.read_bytes()).hexdigest()


def linked_part(target: pathlib.Path) -> pathlib.Path | None:
    """The first path from the repository root down to TARGET that is a symbolic link, or None.
    Writing through such a path could put a file outside docs/brand."""
    path = ROOT
    for part in target.relative_to(ROOT).parts:
        path = path / part
        if path.is_symlink():
            return path
    return None


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("export_dir", type=pathlib.Path)
    parser.add_argument("--check", action="store_true", help="report differences; copy nothing")
    args = parser.parse_args()
    src: pathlib.Path = args.export_dir

    if src.is_symlink():
        print(f"LINK      {src}: the export folder is a symbolic link; nothing copied")
        return 1
    problems = 0
    # A symbolic link in the export folder could bring in a file from outside the export, so
    # every link is refused, and only regular files count as present. Each entry is tested for
    # being a link first, so a link's target is never looked at.
    links: set[str] = set()
    present: set[str] = set()
    for p in src.iterdir():
        if p.is_symlink():
            links.add(p.name)
        elif p.is_file():
            present.add(p.name)
    for name in sorted(links):
        print(f"LINK      {name}: a symbolic link in the export folder; not copied")
        problems += 1
    refused: set[str] = set()
    for name in sorted(present - MAPPING.keys() - DUPLICATES.keys() - IGNORED):
        print(f"UNKNOWN   {name}: not in the mapping; not copied")
        problems += 1
    for dup, original in DUPLICATES.items():
        if dup in present and original in present and sha256(src / dup) != sha256(src / original):
            print(f"DIFFERS   {dup} is no longer identical to {original}; map it separately")
            problems += 1
    for export, rel in sorted(MAPPING.items(), key=lambda kv: kv[1]):
        if export not in present and export not in links:
            print(f"MISSING   {export} (for docs/brand/{rel}) is not a file in the export folder")
            problems += 1
        linked = linked_part(BRAND / rel)
        if linked is not None:
            print(f"LINKED    docs/brand/{rel}: {linked.relative_to(ROOT)} is a symbolic link; not written")
            refused.add(rel)
            problems += 1
    # Validate the whole export set and every destination before copying anything, so a bad set
    # changes nothing.
    if problems and not args.check:
        print(f"{problems} problem(s) found; nothing copied")
        return 1

    for export, rel in sorted(MAPPING.items(), key=lambda kv: kv[1]):
        source, target = src / export, BRAND / rel
        # A refused destination is never read, even by --check, since its link could lead anywhere.
        if export not in present or rel in refused:
            continue
        same = target.exists() and target.read_bytes() == source.read_bytes()
        if same:
            continue
        if args.check:
            print(f"{'STALE' if target.exists() else 'ABSENT':9s} docs/brand/{rel}")
            problems += 1
            continue
        target.parent.mkdir(parents=True, exist_ok=True)
        shutil.copyfile(source, target)
        if target.read_bytes() != source.read_bytes():
            print(f"FAILED    docs/brand/{rel}")
            return 1
        print(f"COPIED    {export} -> docs/brand/{rel}")

    print(f"{len(MAPPING)} mapped files; {problems} problem(s)")
    return 1 if problems else 0


if __name__ == "__main__":
    sys.exit(main())
