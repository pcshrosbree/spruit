#!/usr/bin/env python3
"""Check the brand assets in docs/brand against docs/brand/MANIFEST.tsv.

Brand assets are never altered (AGENTS.md, docs/brand/README.md). The manifest lists every file
in docs/brand that git tracks or would add, except README.md and the manifest itself at the top
of the folder, with its size in bytes and its sha256. The check fails if a file differs from its
line, a listed file is missing or is not a regular file, a file is not listed, git's index holds
a file that is neither on disk nor listed, a path runs through a symbolic link, a name cannot be
written in the manifest, a line is malformed, or a line names a path outside docs/brand. Both
the check and --print fail if docs/brand is not a folder. `just repo-check` runs it. It needs
Python 3.9 or later.

Usage, from the repository root:

    python3 -I tools/brand/check.py          check; exit 1 on any problem
    python3 -I tools/brand/check.py --print  print the manifest that the files in docs/brand need

After adding or replacing an asset, run it with --print, write its output to the manifest, check
the difference, and commit the manifest with the asset. The check compares the files on disk
with the manifest on disk; it cannot tell whether they are committed together.

The file list comes from git (tracked files, and untracked files that git does not ignore), as
for the repository's other checks, so the check needs a git clone.
"""

from __future__ import annotations

import hashlib
import os
import pathlib
import re
import stat
import subprocess
import sys
from collections.abc import Iterable

HEADER = "path\tbytes\tsha256"
MANIFEST = "MANIFEST.tsv"
BRAND = ("docs", "brand")
# Files at the top of docs/brand that the manifest does not list.
EXCLUDED = frozenset({"README.md", MANIFEST})
SHA256 = re.compile(r"[0-9a-f]{64}")
# Up to 19 digits: any real file's size, and few enough for int() on every Python version.
SIZE = re.compile(r"0|[1-9][0-9]{0,18}")


def writable(path: str) -> bool:
    """Whether PATH can be written in the manifest: valid UTF-8, and a path inside the brand folder."""
    try:
        path.encode("utf-8")
    except UnicodeEncodeError:
        return False
    return inside(path)


def inside(path: str) -> bool:
    """Whether PATH, as written in the manifest, names a file inside the brand folder."""
    if "\\" in path or ":" in path or "\t" in path or "\n" in path or "\r" in path or "\0" in path:
        return False
    # An empty part also rules out an empty path and one that starts with "/".
    return all(part not in ("", ".", "..") for part in path.split("/"))


def linked(base: pathlib.Path, path: str) -> str | None:
    """The first part of PATH, below BASE, that is a symbolic link, or None. Reading through one
    could read a file outside the brand folder. A part that cannot be inspected is not counted as a link:
    the caller's own lstat reports why it cannot be read."""
    here = base
    parts = path.split("/")
    for i, part in enumerate(parts):
        here = here / part
        if os.path.islink(here):
            return "/".join(parts[: i + 1])
    return None


def unusable(brand: pathlib.Path, path: str) -> tuple[str, str] | None:
    """Why the file at PATH cannot be read as an asset, as a problem code and a reason, or None: a link
    on its way, or not a regular file (a folder or a pipe, which reading would fail on or wait for)."""
    link = linked(brand, path)
    if link is not None:
        return "LINK     ", f"{link!r} is a symbolic link"
    try:
        mode = os.lstat(brand / path).st_mode
    except OSError as error:
        return "NOTFILE  ", f"cannot be read: {error.strerror}"
    if not stat.S_ISREG(mode):
        return "NOTFILE  ", "is not a regular file"
    return None


def decode(data: bytes) -> tuple[str | None, str | None]:
    """The manifest's bytes as text, with its line endings kept; or None and the problem."""
    try:
        return data.decode("utf-8"), None
    except UnicodeDecodeError:
        return None, "MALFORMED manifest: not UTF-8"


def parse(text: str) -> tuple[dict[str, tuple[int, str]] | None, list[str]]:
    """Read the manifest TEXT. Return its entries (path to size and sha256), or None when the text as a
    whole cannot be read as a manifest, and its problems."""
    problems: list[str] = []
    entries: dict[str, tuple[int, str]] = {}
    if "\r" in text:
        return None, ["MALFORMED manifest: lines must end with LF alone"]
    if not text.endswith("\n"):
        return None, ["MALFORMED manifest: the last line must end with LF"]
    lines = text[:-1].split("\n")
    if lines[0] != HEADER:
        return None, [f"MALFORMED manifest: the first line must be {HEADER!r}"]
    for number, line in enumerate(lines[1:], start=2):
        fields = line.split("\t")
        if len(fields) != 3:
            problems.append(f"MALFORMED line {number}: expected 3 tab-separated fields")
            continue
        path, size, digest = fields
        if not inside(path):
            problems.append(f"OUTSIDE   line {number}: {path!r} is not a path inside docs/brand")
        elif path in EXCLUDED:
            problems.append(f"MALFORMED line {number}: {path} is not listed in the manifest")
        elif not SIZE.fullmatch(size) or not SHA256.fullmatch(digest):
            problems.append(f"MALFORMED line {number}: bytes must be a number, sha256 64 lower-case hex digits")
        elif path in entries:
            problems.append(f"MALFORMED line {number}: {path} is listed twice")
        else:
            entries[path] = (int(size), digest)
    return entries, problems


def check(brand: pathlib.Path, files: list[str], text: str, gone: Iterable[str] = ()) -> list[str]:
    """Compare FILES (paths relative to BRAND, from git) with the manifest TEXT; return the problems.
    GONE are the paths that git's index lists and the disk lacks, such as a file staged and then deleted."""
    entries, problems = parse(text)
    if entries is None:
        return problems  # nothing to compare the files with
    present = set(files) - EXCLUDED
    for path in sorted(present - entries.keys()):
        if writable(path):
            problems.append(f"UNLISTED  {path}: not in the manifest")
        else:
            problems.append(f"BADNAME   {path!r}: cannot be listed in the manifest")
    # A listed path that is gone is reported as MISSING below, so only unlisted ones are reported here.
    for path in sorted(set(gone) - EXCLUDED - entries.keys()):
        name = path if writable(path) else repr(path)
        problems.append(f"INDEXED   {name}: in git's index, but not on disk or in the manifest")
    for path, (size, digest) in sorted(entries.items()):
        if path not in present:
            problems.append(f"MISSING   {path}: listed in the manifest, not in docs/brand")
            continue
        why = unusable(brand, path)
        if why is not None:
            problems.append(f"{why[0]} {path}: {why[1]}")
            continue
        try:
            data = (brand / path).read_bytes()
        except OSError as error:
            problems.append(f"NOTFILE   {path}: cannot be read: {error.strerror}")
            continue
        if len(data) != size:
            problems.append(f"DIFFERS   {path}: {len(data)} bytes, the manifest says {size}")
        elif hashlib.sha256(data).hexdigest() != digest:
            problems.append(f"DIFFERS   {path}: its sha256 is not the manifest's")
    return problems


def render(brand: pathlib.Path, files: list[str]) -> tuple[bytes | None, list[str]]:
    """The manifest for FILES as they are in BRAND, sorted by path, as UTF-8 with LF line ends; or None
    and the names it cannot list."""
    names = sorted(set(files) - EXCLUDED)
    bad = []
    for name in names:
        if not writable(name):
            bad.append(f"{name!r}: cannot be written in the manifest")
            continue
        why = unusable(brand, name)
        if why is not None:
            bad.append(f"{name}: {why[1]}")
    if bad:
        return None, bad
    lines = [HEADER]
    for path in names:
        try:
            data = (brand / path).read_bytes()
        except OSError as error:
            bad.append(f"{path}: cannot be read: {error.strerror}")
            continue
        lines.append(f"{path}\t{len(data)}\t{hashlib.sha256(data).hexdigest()}")
    if bad:
        return None, bad
    return ("\n".join(lines) + "\n").encode("utf-8"), []


def on_disk(path: pathlib.Path) -> bool:
    """Whether PATH is there, as a link or otherwise. Only a path that is not there counts as absent; any other
    error leaves it in, so that the check reports why it cannot be read."""
    try:
        os.lstat(path)
    except (FileNotFoundError, NotADirectoryError):
        return False
    except OSError:
        return True
    return True


def listed(root: pathlib.Path, *which: str) -> list[str]:
    """The paths under docs/brand that `git ls-files` lists with the options WHICH, relative to it."""
    out = subprocess.run(
        ["git", "ls-files", "-z", *which, "--", "/".join(BRAND)],
        cwd=root,
        capture_output=True,
        check=True,
    ).stdout.decode("utf-8", "surrogateescape")
    prefix = "/".join(BRAND) + "/"
    return [n[len(prefix) :] for n in out.split("\0") if n.startswith(prefix)]


def git_files(root: pathlib.Path) -> tuple[list[str], list[str]]:
    """The files under docs/brand that git lists, relative to it, as two lists: those on disk or below
    a link, and those in git's index that the disk lacks."""
    brand = root.joinpath(*BRAND)

    def there(n: str) -> bool:
        # A path below a link stays in, even when the link leads nowhere, so that the check reports the link.
        return linked(brand, n) is not None or on_disk(brand / n)

    files, gone = [], []
    for n in listed(root, "-c"):
        (files if there(n) else gone).append(n)
    # Untracked files are listed from the disk, so one the disk lacks was deleted after git listed it.
    files += [n for n in listed(root, "-o", "--exclude-standard") if there(n)]
    return files, gone


def run(root: pathlib.Path, argv: list[str]) -> tuple[int, bytes, str]:
    """Run the check, or --print, for the clone at ROOT. Return the exit code, stdout and stderr."""
    if argv not in ([], ["--print"]):
        return 2, b"", "usage: python3 -I tools/brand/check.py [--print]\n"
    link = linked(root, "/".join(BRAND))
    if link is not None:
        return 1, b"", f"LINK      {link} is a symbolic link\n"
    brand = root.joinpath(*BRAND)
    # Check the folder before asking git, which lists the index's paths whatever the disk holds. No link
    # is on the way (checked above).
    try:
        mode = os.lstat(brand).st_mode
    except OSError as error:
        return 1, b"", f"NOTFOLDER docs/brand cannot be read: {error.strerror}\n"
    if not stat.S_ISDIR(mode):
        return 1, b"", "NOTFOLDER docs/brand is not a folder\n"
    try:
        files, gone = git_files(root)
    except subprocess.CalledProcessError as error:
        detail = error.stderr.decode("utf-8", "backslashreplace").strip()
        return 1, b"", f"cannot list docs/brand with git: {detail}\n"
    except OSError as error:
        return 1, b"", f"cannot run git: {error.strerror}\n"
    if argv == ["--print"]:
        data, bad = render(brand, files)
        if data is None:
            return 1, b"", "".join(f"cannot print the manifest: {b}\n" for b in bad)
        return 0, data, ""
    why = unusable(brand, MANIFEST)
    if why is not None:
        return 1, f"MISSING   docs/brand/{MANIFEST}: {why[1]}\n".encode(), ""
    try:
        data = (brand / MANIFEST).read_bytes()
    except OSError as error:
        return 1, f"MISSING   docs/brand/{MANIFEST}: cannot be read: {error.strerror}\n".encode(), ""
    text, problem = decode(data)
    problems = [problem] if text is None else check(brand, files, text, gone)
    report = "".join(f"{p}\n" for p in problems)
    report += f"brand: {len(set(files) - EXCLUDED)} files; {len(problems)} problem(s)\n"
    return (1 if problems else 0), report.encode("utf-8", "backslashreplace"), ""


def main() -> int:
    code, out, err = run(pathlib.Path(__file__).resolve().parents[2], sys.argv[1:])
    sys.stdout.buffer.write(out)
    sys.stdout.flush()
    sys.stderr.write(err)
    return code


if __name__ == "__main__":
    sys.exit(main())
