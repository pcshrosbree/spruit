#!/usr/bin/env python3
"""Tests for tools/brand/check.py. Each case breaks one thing and expects exactly one problem.

Run from the repository root: python3 -I tools/brand/test_check.py
"""

from __future__ import annotations

import contextlib
import hashlib
import importlib.util
import os
import pathlib
import shutil
import signal
import stat
import subprocess
import sys
import tempfile
import unittest
from collections.abc import Iterator
from unittest import mock

sys.dont_write_bytecode = True  # importing check.py must not leave a __pycache__ in the clone
_spec = importlib.util.spec_from_file_location("check", pathlib.Path(__file__).with_name("check.py"))
assert _spec is not None and _spec.loader is not None
check = importlib.util.module_from_spec(_spec)
_spec.loader.exec_module(check)

FILES = {"logo/a.svg": b"<svg/>\n", "icon/b.png": b"\x89PNG fake"}
DIGEST = "a" * 64


def line(path: str, data: bytes) -> str:
    return f"{path}\t{len(data)}\t{hashlib.sha256(data).hexdigest()}"


def manifest(*extra: str, skip: str = "") -> str:
    lines = [check.HEADER] + [line(p, d) for p, d in sorted(FILES.items()) if p != skip] + list(extra)
    return "\n".join(lines) + "\n"


def can_link() -> bool:
    with tempfile.TemporaryDirectory() as d:
        try:
            (pathlib.Path(d) / "l").symlink_to(d)
        except (OSError, NotImplementedError):
            return False
    return True


LINKS = can_link()
# Unix only: a test that could block (reading a named pipe) fails after a few seconds instead.
CAN_TIME_OUT = hasattr(signal, "SIGALRM") and hasattr(os, "mkfifo")
# Unreadable files need a user that permissions bind, so not root.
CAN_DENY = os.name != "nt" and hasattr(os, "geteuid") and os.geteuid() != 0


@contextlib.contextmanager
def deadline(seconds: int) -> Iterator[None]:
    def expired(_signum: int, _frame: object) -> None:
        raise AssertionError(f"still running after {seconds} s: a read is waiting")

    previous = signal.signal(signal.SIGALRM, expired)
    signal.alarm(seconds)
    try:
        yield
    finally:
        signal.alarm(0)
        signal.signal(signal.SIGALRM, previous)


class ParseTest(unittest.TestCase):
    """One format guard per case: the manifest's text alone, no files."""

    def assert_one(self, text: str, code: str) -> None:
        _entries, problems = check.parse(text)
        self.assertEqual(len(problems), 1, problems)
        self.assertTrue(problems[0].startswith(code), problems)

    def test_well_formed_manifest_has_no_problems(self) -> None:
        self.assertEqual(
            check.parse(manifest()), ({p: (len(d), hashlib.sha256(d).hexdigest()) for p, d in FILES.items()}, [])
        )

    def test_two_fields_are_malformed(self) -> None:
        self.assert_one(manifest("logo/x.svg\t12"), "MALFORMED")

    def test_upper_case_digest_is_malformed(self) -> None:
        self.assert_one(manifest("logo/x.svg\t12\t" + "A" * 64), "MALFORMED")

    def test_leading_zero_size_is_malformed(self) -> None:
        self.assert_one(manifest("logo/x.svg\t012\t" + DIGEST), "MALFORMED")

    def test_nineteen_digit_size_is_accepted(self) -> None:
        entries, problems = check.parse(manifest("logo/x.svg\t" + "9" * 19 + "\t" + DIGEST))
        self.assertEqual((problems, entries["logo/x.svg"]), ([], (10**19 - 1, DIGEST)))

    def test_nul_in_path_is_outside(self) -> None:
        self.assert_one(manifest("logo/x\0y.svg\t12\t" + DIGEST), "OUTSIDE")

    def test_twenty_digit_size_is_malformed(self) -> None:
        self.assert_one(manifest("logo/x.svg\t1" + "0" * 19 + "\t" + DIGEST), "MALFORMED")

    def test_duplicate_line_is_malformed(self) -> None:
        self.assert_one(manifest(line("logo/a.svg", FILES["logo/a.svg"])), "MALFORMED")

    def test_listed_readme_is_malformed(self) -> None:
        self.assert_one(manifest(f"README.md\t1\t{DIGEST}"), "MALFORMED")

    def test_wrong_header_is_malformed(self) -> None:
        self.assert_one(manifest().replace(check.HEADER, "path\tsha256\tbytes", 1), "MALFORMED")

    def test_bare_cr_is_malformed(self) -> None:
        self.assert_one(manifest().replace("logo/a.svg\t", "logo/a.svg\r\t", 1), "MALFORMED")

    def test_missing_final_newline_is_malformed(self) -> None:
        self.assert_one(manifest()[:-1], "MALFORMED manifest")

    def test_parent_path_is_outside(self) -> None:
        self.assert_one(manifest(f"../secret.png\t1\t{DIGEST}"), "OUTSIDE")

    def test_dot_path_is_outside(self) -> None:
        self.assert_one(manifest(f"./logo/x.png\t1\t{DIGEST}"), "OUTSIDE")

    def test_absolute_path_is_outside(self) -> None:
        self.assert_one(manifest(f"/etc/secret.png\t1\t{DIGEST}"), "OUTSIDE")

    def test_backslash_path_is_outside(self) -> None:
        self.assert_one(manifest(f"..\\secret.png\t1\t{DIGEST}"), "OUTSIDE")

    def test_drive_path_is_outside(self) -> None:
        self.assert_one(manifest(f"C:secret.png\t1\t{DIGEST}"), "OUTSIDE")

    def test_invalid_utf8_is_malformed(self) -> None:
        text, problem = check.decode(b"path\tbytes\tsha256\n\xff\n")
        self.assertIsNone(text)
        self.assertTrue(problem.startswith("MALFORMED"))


class CompareTest(unittest.TestCase):
    """One comparison guard per case: files on disk against a well-formed manifest."""

    def setUp(self) -> None:
        self._tmp = tempfile.TemporaryDirectory()
        self.brand = pathlib.Path(self._tmp.name) / "brand"
        for path, data in FILES.items():
            (self.brand / path).parent.mkdir(parents=True, exist_ok=True)
            (self.brand / path).write_bytes(data)
        (self.brand / "README.md").write_text("# Brand\n")
        self.files = sorted([*FILES, "README.md", "MANIFEST.tsv"])

    def tearDown(self) -> None:
        self._tmp.cleanup()

    def problems(self, text: str | None = None, files: list[str] | None = None) -> list[str]:
        return check.check(self.brand, self.files if files is None else files, manifest() if text is None else text)

    def assert_one(self, problems: list[str], code: str) -> None:
        self.assertEqual(len(problems), 1, problems)
        self.assertTrue(problems[0].startswith(code), problems)

    def test_clean_folder_passes(self) -> None:
        self.assertEqual(self.problems(), [])

    def test_unparsable_manifest_reports_only_itself(self) -> None:
        text = manifest().replace(check.HEADER, "path\tsha256\tbytes", 1)
        self.assert_one(self.problems(text), "MALFORMED manifest")

    def test_changed_byte_is_caught(self) -> None:
        (self.brand / "logo/a.svg").write_bytes(b"<svg/>\r")  # same size, one byte changed
        self.assert_one(self.problems(), "DIFFERS")

    def test_wrong_size_is_caught(self) -> None:
        data = FILES["logo/a.svg"]
        wrong = f"logo/a.svg\t{len(data) + 1}\t{hashlib.sha256(data).hexdigest()}"
        self.assert_one(self.problems(manifest(wrong, skip="logo/a.svg")), "DIFFERS")

    def test_extra_file_is_caught(self) -> None:
        (self.brand / "logo/c.svg").write_bytes(b"<svg/>")
        self.assert_one(self.problems(files=[*self.files, "logo/c.svg"]), "UNLISTED")

    def test_nested_readme_is_not_excluded(self) -> None:
        (self.brand / "logo/README.md").write_text("# Logo\n")
        self.assert_one(self.problems(files=[*self.files, "logo/README.md"]), "UNLISTED")

    def test_missing_file_is_caught(self) -> None:
        (self.brand / "icon/b.png").unlink()
        self.assert_one(self.problems(files=[f for f in self.files if f != "icon/b.png"]), "MISSING")

    @unittest.skipUnless(LINKS, "no symbolic links here")
    def test_linked_file_is_caught(self) -> None:
        outside = pathlib.Path(self._tmp.name) / "b.png"
        outside.write_bytes(FILES["icon/b.png"])  # same bytes, so only the link guard can catch it
        (self.brand / "icon/b.png").unlink()
        (self.brand / "icon/b.png").symlink_to(outside)
        self.assert_one(self.problems(), "LINK")

    @unittest.skipUnless(LINKS, "no symbolic links here")
    def test_linked_folder_is_caught(self) -> None:
        outside = pathlib.Path(self._tmp.name) / "icons-elsewhere"
        shutil.move(str(self.brand / "icon"), str(outside))  # same bytes, reached through a link
        (self.brand / "icon").symlink_to(outside, target_is_directory=True)
        self.assert_one(self.problems(), "LINK")

    def test_folder_in_place_of_a_file_is_caught(self) -> None:
        (self.brand / "icon/b.png").unlink()
        (self.brand / "icon/b.png").mkdir()
        problems = self.problems()
        self.assert_one(problems, "NOTFILE")
        self.assertIn("is not a regular file", problems[0])

    @unittest.skipUnless(CAN_TIME_OUT, "no named pipes or alarms here")
    def test_pipe_in_place_of_a_file_is_caught(self) -> None:
        (self.brand / "icon/b.png").unlink()
        os.mkfifo(self.brand / "icon/b.png")  # reading it would wait for a writer
        with deadline(5):
            self.assert_one(self.problems(), "NOTFILE")

    @unittest.skipUnless(CAN_DENY, "permissions do not bind here")
    def test_unreadable_file_is_reported(self) -> None:
        (self.brand / "icon/b.png").chmod(0)  # the folder stays writable, so cleanup can still delete it
        self.assert_one(self.problems(), "NOTFILE")

    def test_file_that_cannot_be_inspected_is_reported(self) -> None:
        # lstat fails for one asset that is otherwise readable, as it can when a folder on the
        # way loses its search permission between the listing and the check.
        target = self.brand / "icon/b.png"
        real = os.lstat

        def lstat(path: object, *args: object, **kwargs: object) -> os.stat_result:
            if pathlib.Path(path) == target:  # type: ignore[arg-type]
                raise PermissionError(13, "Permission denied", str(path))
            return real(path, *args, **kwargs)  # type: ignore[arg-type]

        with mock.patch.object(check.os, "lstat", lstat):
            problems = self.problems()
        self.assert_one(problems, "NOTFILE   icon/b.png: cannot be read: Permission denied")

    def test_change_past_the_first_4096_bytes_is_caught(self) -> None:
        big = bytes(range(256)) * 40  # 10240 bytes: a five-digit size
        (self.brand / "logo/big.svg").write_bytes(big)
        files = [*self.files, "logo/big.svg"]
        text = manifest(line("logo/big.svg", big))
        self.assertEqual(self.problems(text, files), [])
        (self.brand / "logo/big.svg").write_bytes(big[:4500] + b"\x00" + big[4501:])  # same size
        self.assert_one(self.problems(text, files), "DIFFERS")

    def test_render_matches_a_written_manifest(self) -> None:
        self.assertEqual(check.render(self.brand, self.files), (manifest().encode(), []))

    @unittest.skipUnless(CAN_TIME_OUT, "no named pipes or alarms here")
    def test_render_refuses_a_pipe(self) -> None:
        (self.brand / "icon/b.png").unlink()
        os.mkfifo(self.brand / "icon/b.png")
        with deadline(5):
            data, bad = check.render(self.brand, self.files)
        self.assertIsNone(data)
        self.assertEqual(len(bad), 1, bad)

    @unittest.skipUnless(CAN_DENY, "permissions do not bind here")
    def test_render_reports_an_unreadable_file(self) -> None:
        (self.brand / "icon/b.png").chmod(0)  # the folder stays writable, so cleanup can still delete it
        data, bad = check.render(self.brand, self.files)
        self.assertIsNone(data)
        self.assertEqual(len(bad), 1, bad)

    @unittest.skipIf(os.name == "nt", "not allowed in a Windows file name")
    def test_render_does_not_inspect_a_rejected_name(self) -> None:
        (self.brand / "logo/x\ty.svg").write_bytes(b"<svg/>")
        with mock.patch.object(check, "unusable", wraps=check.unusable) as spy:
            check.render(self.brand, [*self.files, "logo/x\ty.svg"])
        self.assertNotIn("logo/x\ty.svg", [c.args[1] for c in spy.call_args_list])

    def test_render_refuses_a_folder(self) -> None:
        (self.brand / "icon/b.png").unlink()
        (self.brand / "icon/b.png").mkdir()
        data, bad = check.render(self.brand, self.files)
        self.assertIsNone(data)
        self.assertEqual(len(bad), 1, bad)
        self.assertIn("is not a regular file", bad[0])

    def assert_render_refuses(self, name: str) -> None:
        (self.brand / name).write_bytes(b"<svg/>")
        data, bad = check.render(self.brand, [*self.files, name])
        self.assertIsNone(data)
        self.assertEqual(len(bad), 1, bad)

    @unittest.skipIf(os.name == "nt", "not allowed in a Windows file name")
    def test_render_refuses_a_name_with_a_tab(self) -> None:
        self.assert_render_refuses("logo/x\ty.svg")

    @unittest.skipIf(os.name == "nt", "not allowed in a Windows file name")
    def test_render_refuses_a_name_with_a_newline(self) -> None:
        self.assert_render_refuses("logo/x\ny.svg")

    @unittest.skipIf(os.name == "nt", "not allowed in a Windows file name")
    def test_render_refuses_a_name_with_a_cr(self) -> None:
        self.assert_render_refuses("logo/x\ry.svg")

    @unittest.skipIf(os.name == "nt", "not allowed in a Windows file name")
    def test_render_refuses_a_name_with_a_backslash(self) -> None:
        self.assert_render_refuses("logo/x\\y.svg")

    @unittest.skipUnless(LINKS, "no symbolic links here")
    def test_render_refuses_a_link(self) -> None:
        (self.brand / "icon/b.png").unlink()
        (self.brand / "icon/b.png").symlink_to(self.brand / "logo/a.svg")
        data, bad = check.render(self.brand, self.files)
        self.assertIsNone(data)
        self.assertEqual(len(bad), 1, bad)


def remove_tree(path: pathlib.Path) -> None:
    """Delete a folder git wrote, read-only files included: git writes its objects read-only, and
    Windows refuses to delete a read-only file."""
    for child in path.rglob("*"):
        if child.is_file() and not child.is_symlink():
            child.chmod(stat.S_IREAD | stat.S_IWRITE)
    shutil.rmtree(path)


@unittest.skipUnless(shutil.which("git"), "git is not installed")
class CommandTest(unittest.TestCase):
    """The command end to end, in a scratch git clone: discovery, links, line ends and exit codes."""

    def setUp(self) -> None:
        self._tmp = tempfile.TemporaryDirectory()
        self.root = pathlib.Path(self._tmp.name) / "clone"
        self.brand = self.root / "assets"
        for path, data in FILES.items():
            (self.brand / path).parent.mkdir(parents=True, exist_ok=True)
            (self.brand / path).write_bytes(data)
        (self.brand / "README.md").write_text("# Brand\n")
        (self.brand / "MANIFEST.tsv").write_bytes(manifest().encode())
        self.git("init", "-q")
        self.git("add", "-A")

    def tearDown(self) -> None:
        self._tmp.cleanup()

    @staticmethod
    def scratch_env() -> dict[str, str]:
        """The environment for git in the scratch clone. Git runs hooks and aliases with GIT_DIR,
        GIT_INDEX_FILE and the like set for the outer clone; left in place, they would point every git
        call here, the check's own included, at that clone. The contributor's global and system git
        configuration is left out too, and so is git's default excludes file: either could change which
        fixtures git lists."""
        env = {k: v for k, v in os.environ.items() if not k.startswith("GIT_")}
        env.update(GIT_CONFIG_GLOBAL=os.devnull, GIT_CONFIG_NOSYSTEM="1")
        env.update(GIT_CONFIG_COUNT="1", GIT_CONFIG_KEY_0="core.excludesFile", GIT_CONFIG_VALUE_0=os.devnull)
        return env

    def git(self, *args: str) -> str:
        return subprocess.run(
            ["git", "-c", "core.autocrlf=false", *args],
            cwd=self.root,
            check=True,
            capture_output=True,
            text=True,
            env=self.scratch_env(),
        ).stdout

    def run_check(self, *argv: str) -> tuple[int, bytes, str]:
        with mock.patch.dict(os.environ, self.scratch_env(), clear=True):
            return check.run(self.root, list(argv))

    def outer(self) -> tuple[dict[str, str], pathlib.Path]:
        """GIT_DIR and GIT_INDEX_FILE for an empty decoy repository, as a hook in it would leave them."""
        decoy = pathlib.Path(self._tmp.name) / "decoy"
        decoy.mkdir()
        subprocess.run(["git", "init", "-q"], cwd=decoy, check=True, capture_output=True, env=self.scratch_env())
        index = decoy / ".git" / "index"
        return {"GIT_DIR": str(decoy / ".git"), "GIT_INDEX_FILE": str(index)}, index

    def test_git_in_the_scratch_clone_ignores_outer_variables(self) -> None:
        outer, index = self.outer()
        with mock.patch.dict(os.environ, outer):
            self.git("add", "-A")
        self.assertFalse(index.exists(), "the outer repository's index was written")

    def test_the_check_ignores_outer_variables(self) -> None:
        # A tracked file that an ignore rule covers: listed from the scratch index, not as an untracked
        # file of the empty decoy index, so a check that read the decoy would report it missing.
        (self.root / ".gitignore").write_text("*.png\n")
        self.git("add", "-f", "-A")
        outer, _index = self.outer()
        with mock.patch.dict(os.environ, outer):
            code, out, _err = self.run_check()
        self.assertEqual(code, 0, out)

    def test_clean_clone_exits_0(self) -> None:
        code, out, _err = self.run_check()
        self.assertEqual(code, 0, out)

    def test_bad_arguments_exit_2(self) -> None:
        self.assertEqual(self.run_check("--write")[0], 2)

    def test_missing_manifest_exits_1(self) -> None:
        (self.brand / "MANIFEST.tsv").unlink()
        self.assertEqual(self.run_check()[0], 1)

    def test_crlf_manifest_file_exits_1(self) -> None:
        (self.brand / "MANIFEST.tsv").write_bytes(manifest().replace("\n", "\r\n").encode())
        code, out, _err = self.run_check()
        self.assertEqual(code, 1, out)
        self.assertIn(b"MALFORMED manifest: lines must end with LF alone", out)

    def test_failed_git_listing_is_reported(self) -> None:
        remove_tree(self.root / ".git")
        (self.root / ".git").write_text("gitdir: missing\n")  # git stops here, without searching above the clone
        code, out, err = self.run_check()
        self.assertEqual((code, out), (1, b""))
        self.assertIn("cannot list assets with git: fatal:", err)

    @unittest.skipUnless(CAN_DENY, "permissions do not bind here")
    def test_unreadable_manifest_is_reported(self) -> None:
        (self.brand / "MANIFEST.tsv").chmod(0)  # the folder stays writable, so cleanup can still delete it
        code, out, _err = self.run_check()
        self.assertEqual(code, 1, out)
        self.assertTrue(out.startswith(b"MISSING   assets/MANIFEST.tsv: cannot be read"), out)

    def test_contributor_git_config_is_ignored(self) -> None:
        home = pathlib.Path(self._tmp.name) / "home"
        (home / "template" / "info").mkdir(parents=True)
        (home / "template" / "info" / "exclude").write_text("*.png\n")  # copied into every new clone
        (home / ".gitconfig").write_text(f"[init]\n\ttemplateDir = {(home / 'template').as_posix()}\n")
        remove_tree(self.root / ".git")
        (self.brand / "icon/new.png").write_bytes(b"\x89PNG new")
        with mock.patch.dict(os.environ, {"HOME": str(home), "XDG_CONFIG_HOME": str(home / ".config")}):
            self.git("init", "-q")
            self.git("add", "-A")
            code, out, _err = self.run_check()
        self.assertEqual(code, 1, out)
        self.assertIn(b"UNLISTED  icon/new.png", out)

    def test_contributor_default_ignore_file_is_ignored(self) -> None:
        config = pathlib.Path(self._tmp.name) / "config"
        (config / "git").mkdir(parents=True)
        (config / "git" / "ignore").write_text("*.png\n")  # git's default global excludes file
        (self.brand / "icon/new.png").write_bytes(b"\x89PNG new")
        with mock.patch.dict(os.environ, {"XDG_CONFIG_HOME": str(config)}):
            code, out, _err = self.run_check()
        self.assertEqual(code, 1, out)
        self.assertIn(b"UNLISTED  icon/new.png", out)

    @unittest.skipUnless(LINKS, "no symbolic links here")
    def test_print_reports_a_file_below_a_dangling_link(self) -> None:
        shutil.rmtree(self.brand / "icon")
        (self.brand / "icon").symlink_to(pathlib.Path(self._tmp.name) / "nowhere", target_is_directory=True)
        code, out, err = self.run_check("--print")
        self.assertEqual((code, out), (1, b""))
        self.assertIn("icon/b.png: 'icon' is a symbolic link", err)

    def test_git_that_cannot_start_is_reported(self) -> None:
        empty = pathlib.Path(self._tmp.name) / "empty-bin"
        empty.mkdir()
        with mock.patch.dict(os.environ, {"PATH": str(empty)}):
            code, out, err = self.run_check()
        self.assertEqual((code, out), (1, b""))
        self.assertTrue(err.startswith("cannot run git: "), err)

    def test_file_under_a_folder_replaced_by_a_file_is_missing(self) -> None:
        shutil.rmtree(self.brand / "icon")
        (self.brand / "icon").write_bytes(b"not a folder")
        code, out, _err = self.run_check()
        self.assertEqual(code, 1, out)
        self.assertIn(b"MISSING   icon/b.png", out)

    @unittest.skipUnless(CAN_DENY, "permissions do not bind here")
    def test_print_reports_a_file_in_an_unreadable_folder(self) -> None:
        icon = self.brand / "icon"
        icon.chmod(0)
        try:
            code, out, err = self.run_check("--print")
        finally:
            icon.chmod(0o755)
        self.assertEqual((code, out), (1, b""))
        self.assertIn("icon/b.png", err)

    def test_untracked_file_is_found(self) -> None:
        (self.brand / "logo/new.svg").write_bytes(b"<svg/>")
        code, out, _err = self.run_check()
        self.assertEqual(code, 1, out)
        self.assertIn(b"UNLISTED", out)

    def test_ignored_file_is_left_out(self) -> None:
        (self.root / ".gitignore").write_text("*.tmp\n")
        (self.brand / "logo/scratch.tmp").write_bytes(b"x")
        code, out, _err = self.run_check()
        self.assertEqual(code, 0, out)

    def test_deleted_tracked_file_is_missing(self) -> None:
        (self.brand / "icon/b.png").unlink()
        code, out, _err = self.run_check()
        self.assertEqual(code, 1, out)
        self.assertIn(b"MISSING", out)

    def test_deleted_listed_file_is_only_missing(self) -> None:
        (self.brand / "icon/b.png").unlink()  # still in the index, and listed
        code, out, _err = self.run_check()
        self.assertEqual(code, 1, out)
        problems = out.splitlines()[:-1]  # the last line is the count
        self.assertEqual(problems, [b"MISSING   icon/b.png: listed in the manifest, not in assets/"])

    def test_untracked_file_deleted_after_listing_is_not_reported(self) -> None:
        real = subprocess.run
        injected = []

        def listing(args: list[str], **kwargs: object) -> subprocess.CompletedProcess[bytes]:
            result = real(args, **kwargs)
            # Any listing of untracked files (-o, alone or among short options such as -co) also lists an
            # untracked file that is gone by the time the check looks.
            if any(a.startswith("-") and not a.startswith("--") and "o" in a for a in args[2:]):
                result.stdout += b"assets/logo/vanished.svg\0"
                injected.append(args)
            return result

        with mock.patch.object(check.subprocess, "run", listing):
            code, out, _err = self.run_check()
        self.assertTrue(injected, "the check listed no untracked files")
        self.assertEqual(code, 0, out)

    def stage_then_delete(self, name: str) -> None:
        (self.brand / name).write_bytes(b"\x89PNG new")
        self.git("add", "-A")
        (self.brand / name).unlink()

    def test_staged_file_deleted_from_disk_is_reported(self) -> None:
        self.stage_then_delete("icon/new.png")
        code, out, _err = self.run_check()
        self.assertEqual(code, 1, out)
        self.assertIn(b"INDEXED   icon/new.png: in git's index, but not on disk or in the manifest", out)

    @unittest.skipIf(os.name == "nt", "not allowed in a Windows file name")
    def test_staged_name_that_cannot_be_listed_is_quoted(self) -> None:
        self.stage_then_delete("icon/new\tx.png")
        code, out, _err = self.run_check()
        self.assertEqual(code, 1, out)
        self.assertIn(b"INDEXED   'icon/new\\tx.png'", out)

    def test_readme_deleted_from_disk_passes(self) -> None:
        (self.brand / "README.md").unlink()  # still in the index, and never listed
        code, out, _err = self.run_check()
        self.assertEqual(code, 0, out)

    def test_print_leaves_out_a_file_only_the_index_holds(self) -> None:
        self.stage_then_delete("icon/new.png")
        self.assertEqual(self.run_check("--print"), (0, manifest().encode(), ""))

    def replace_brand_with_a_file(self) -> None:
        shutil.rmtree(self.brand)
        self.brand.write_bytes(b"x\n")  # git's index still lists every asset

    def test_print_refuses_a_file_at_the_brand_folder(self) -> None:
        self.replace_brand_with_a_file()
        self.assertEqual(self.run_check("--print"), (1, b"", "NOTFOLDER assets is not a folder\n"))

    def test_check_refuses_a_file_at_the_brand_folder(self) -> None:
        self.replace_brand_with_a_file()
        self.assertEqual(self.run_check(), (1, b"", "NOTFOLDER assets is not a folder\n"))

    @unittest.skipUnless(CAN_TIME_OUT, "no named pipes or alarms here")
    def test_print_refuses_a_pipe_at_the_brand_folder(self) -> None:
        shutil.rmtree(self.brand)
        os.mkfifo(self.brand)  # neither a folder nor a regular file
        with deadline(5):
            self.assertEqual(self.run_check("--print"), (1, b"", "NOTFOLDER assets is not a folder\n"))

    def test_print_refuses_a_missing_brand_folder(self) -> None:
        shutil.rmtree(self.brand)
        code, out, err = self.run_check("--print")
        self.assertEqual((code, out), (1, b""))
        self.assertTrue(err.startswith("NOTFOLDER assets cannot be read: "), err)

    @unittest.skipUnless(LINKS, "no symbolic links here")
    def test_linked_manifest_exits_1(self) -> None:
        real = self.root / "elsewhere.tsv"
        real.write_bytes(manifest().encode())  # a correct manifest, reached through a link
        (self.brand / "MANIFEST.tsv").unlink()
        (self.brand / "MANIFEST.tsv").symlink_to(real)
        self.assertEqual(self.run_check()[0], 1)

    @unittest.skipUnless(LINKS, "no symbolic links here")
    def test_linked_brand_folder_exits_1(self) -> None:
        moved = self.root / "brand-elsewhere"
        shutil.move(str(self.brand), str(moved))
        self.brand.symlink_to(moved, target_is_directory=True)
        # The link check, not the folder check after it, must report this: both would exit 1.
        self.assertEqual(self.run_check(), (1, b"", "LINK      assets is a symbolic link\n"))

    def test_print_writes_the_manifest_with_lf(self) -> None:
        self.assertEqual(self.run_check("--print"), (0, manifest().encode(), ""))

    @unittest.skipUnless(LINKS, "no symbolic links here")
    def test_print_refuses_a_link(self) -> None:
        (self.brand / "icon/b.png").unlink()
        (self.brand / "icon/b.png").symlink_to(self.brand / "logo/a.svg")
        self.assertEqual(self.run_check("--print")[0], 1)

    def test_bare_cr_manifest_file_exits_1(self) -> None:
        (self.brand / "MANIFEST.tsv").write_bytes(manifest().replace("\n", "\r").encode())
        code, out, _err = self.run_check()
        self.assertEqual(code, 1, out)
        self.assertIn(b"lines must end with LF alone", out)

    def test_manifest_folder_exits_1(self) -> None:
        (self.brand / "MANIFEST.tsv").unlink()
        (self.brand / "MANIFEST.tsv").mkdir()
        self.assertEqual(self.run_check()[0], 1)

    def add_undecodable_name(self) -> None:
        with open(os.fsencode(self.brand / "logo") + b"/bad-\xff.svg", "wb") as f:
            f.write(b"<svg/>")

    @unittest.skipUnless(sys.platform.startswith("linux"), "needs a file system that allows any bytes in a name")
    def test_undecodable_name_is_reported_by_the_check(self) -> None:
        self.add_undecodable_name()
        code, out, _err = self.run_check()
        self.assertEqual(code, 1, out)
        self.assertIn(b"BADNAME", out)

    @unittest.skipUnless(sys.platform.startswith("linux"), "needs a file system that allows any bytes in a name")
    def test_undecodable_name_is_refused_by_print(self) -> None:
        self.add_undecodable_name()
        self.assertEqual(self.run_check("--print")[0], 1)

    def script(self, *argv: str) -> subprocess.CompletedProcess[bytes]:
        """Run a copy of check.py as a program in the scratch clone, as `just repo-check` does."""
        script = self.root / "tools" / "brand" / "check.py"
        if not script.exists():
            script.parent.mkdir(parents=True)
            shutil.copy(pathlib.Path(check.__file__), script)
        return subprocess.run([sys.executable, "-I", str(script), *argv], capture_output=True, env=self.scratch_env())

    def test_script_exits_0_on_a_clean_clone(self) -> None:
        self.assertEqual(self.script().returncode, 0)

    def test_script_exits_1_on_a_changed_file(self) -> None:
        (self.brand / "logo/a.svg").write_bytes(b"<svg/>\r")
        self.assertEqual(self.script().returncode, 1)

    def test_script_prints_the_manifest(self) -> None:
        self.assertEqual(self.script("--print").stdout, manifest().encode())

    def test_script_print_exits_0(self) -> None:
        self.assertEqual(self.script("--print").returncode, 0)

    def test_script_reports_a_changed_file_on_stdout(self) -> None:
        (self.brand / "logo/a.svg").write_bytes(b"<svg/>\r")
        self.assertIn(b"DIFFERS", self.script().stdout)


if __name__ == "__main__":
    unittest.main()
