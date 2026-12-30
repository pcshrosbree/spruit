#!/usr/bin/env python3
"""Tests of .githooks/pre-commit and pre-push: which checks they start, and that they stop git after a failure.

git runs both hooks in a scratch repository. Stand-ins for `just` and .githooks/lib/repo-check.sh note how
they were called and check nothing.

Run from the repository root: python3 -I tools/githooks/test_hooks.py
"""

from __future__ import annotations

import os
import pathlib
import re
import shutil
import stat
import subprocess
import tempfile
import unittest

HOOKS = pathlib.Path(__file__).resolve().parents[2] / ".githooks"

LINT = "repo-check.sh lint"
LINKS = "repo-check.sh links"
RUST = "just rust-fmt-check,rust-clippy"
DOTNET = "just dotnet-format-check"
SPIKES = "just spikes-format-check"
RUST_TESTS = "just rust-test"
DOTNET_TESTS = "just dotnet-test,docs-test"

# Notes its own name and arguments, with commas between the arguments, in a file of its own, since
# pre-commit starts its checks at the same time, and fails if it is the check that FAILING names.
STAND_IN = """#!/bin/sh
IFS=,
call="${0##*/} $*"
printf '%s\\n' "$call" >"$(mktemp "$STARTED/XXXXXX")"
[ "$call" != "${FAILING:-}" ]
"""

# The pattern in each call of touched, or of touches, in a hook.
PATTERN = re.compile(r"""(?<=\btouche[ds] )('[^']*'|"[^"]*")""")

CONFIG = f"""
[user]
    name = test
    email = test@example.com
[core]
    autocrlf = false
    excludesFile = {os.devnull}
    hooksPath = .githooks
[remote "origin"]
    url = ../origin
    fetch = +refs/heads/*:refs/remotes/origin/*
"""


def remove_read_only(function, path, _error) -> None:
    """git writes its objects read-only, and Windows refuses to delete such a file."""
    os.chmod(path, stat.S_IWRITE)
    function(path)


class HooksTest(unittest.TestCase):
    def setUp(self) -> None:
        self.tmp = pathlib.Path(tempfile.mkdtemp())
        self.addCleanup(shutil.rmtree, self.tmp, onerror=remove_read_only)
        self.root = self.tmp / "clone"
        self.started = self.tmp / "started"
        self.started.mkdir()
        shutil.copytree(HOOKS, self.root / ".githooks")
        self.stand_in(self.root / ".githooks/lib/repo-check.sh")
        self.stand_in(self.tmp / "bin/just")
        # Hooks and aliases inherit GIT_DIR and the like, which would lead git here to the contributor's clone.
        self.env = {k: v for k, v in os.environ.items() if not k.startswith("GIT_") and k != "FAILING"}
        self.env.update(
            PATH=f"{self.tmp / 'bin'}{os.pathsep}{os.environ['PATH']}",
            STARTED=self.started.as_posix(),
            GIT_CONFIG_GLOBAL=os.devnull,
            GIT_CONFIG_NOSYSTEM="1",
        )
        # A colon in the temporary folder's path splits PATH there, and the hooks would find the real `just`.
        self.git("-c", "alias.which-just=!just --version", "which-just")
        self.assertEqual(self.calls(), ["just --version"], "just is not the stand-in; no hook was run")
        self.git("init", "-q", "--bare", "../origin")
        self.git("init", "-q")
        with (self.root / ".git/config").open("a", encoding="utf-8") as config:
            config.write(CONFIG)
        self.write("README")
        self.git("add", ".")
        self.git("commit", "-q", "--no-verify", "-m", "start")
        self.git("push", "-q", "--no-verify", "origin", "HEAD:refs/heads/main")

    def stand_in(self, path: pathlib.Path) -> None:
        path.parent.mkdir(exist_ok=True)
        path.write_text(STAND_IN, newline="\n")
        path.chmod(0o755)

    def git(self, *args: str, **env: str) -> str:
        return self.run_git(*args, check=True, **env).stdout.strip()

    def run_git(self, *args: str, check: bool = False, **env: str) -> subprocess.CompletedProcess[str]:
        return subprocess.run(
            ["git", *args],
            cwd=self.root,
            check=check,
            stdout=subprocess.PIPE,
            stderr=subprocess.STDOUT,
            encoding="utf-8",
            errors="replace",
            env={**self.env, **env},
        )

    def write(self, *paths: str) -> None:
        for path in paths:
            (self.root / path).parent.mkdir(parents=True, exist_ok=True)
            (self.root / path).write_text(f"{path}\n", encoding="utf-8")

    def calls(self) -> list[str]:
        """The checks that started since the last call, in the order of the alphabet."""
        notes = list(self.started.iterdir())
        found = sorted(note.read_text(encoding="utf-8").strip() for note in notes)
        for note in notes:
            note.unlink()
        return found

    def commit(self, *options: str, **env: str) -> list[str]:
        """Commit everything through pre-commit, and return the checks that it started."""
        self.git("add", "--all")
        self.git("commit", "-q", "-m", "change", *options, **env)
        return self.calls()

    def push(self, *refs: str) -> list[str]:
        """Push through pre-push, and return the checks that it started."""
        self.git("push", "-q", "origin", *(refs or ["HEAD:refs/heads/main"]))
        return self.calls()

    def assert_commit_stops(self, started: list[str], **env: str) -> None:
        before = self.git("rev-parse", "HEAD")
        result = self.run_git("commit", "-q", "-m", "change", **env)
        after = self.git("rev-parse", "HEAD")
        self.git("reset", "-q", "--soft", before)
        self.assertNotEqual(result.returncode, 0, result.stdout)
        self.assertEqual(after, before)
        self.assertEqual(self.calls(), sorted(started), result.stdout)

    def assert_push_stops(self, started: list[str], **env: str) -> None:
        result = self.run_git("push", "-q", "origin", "HEAD:refs/heads/new", **env)
        self.assertNotEqual(result.returncode, 0, result.stdout)
        self.assertEqual(self.git("ls-remote", "origin", "refs/heads/new"), "")
        self.assertEqual(self.calls(), sorted(started), result.stdout)

    def test_each_area_starts_its_checks(self) -> None:
        for path, on_commit, on_push in (
            ("notes/rust/a.txt", [], []),
            ("rust/src/lib.rs", [RUST], [RUST_TESTS]),
            ("clippy.toml", [RUST], [RUST_TESTS]),
            ("dotnet/src/A.cs", [DOTNET], [DOTNET_TESTS]),
            ("tools/a.cs", [DOTNET], [DOTNET_TESTS]),
            ("docs/a.md", [LINKS], []),
            ("spikes/a/A.cs", [SPIKES], []),
            ("spikes/a/a.py", [], []),
            ("just/spikes.just", [SPIKES], []),
            ("justfile", [], [RUST_TESTS, DOTNET_TESTS]),
            ("spec/a.txt", [], [RUST_TESTS, DOTNET_TESTS]),
            ("testdata/a.bin", [], [RUST_TESTS, DOTNET_TESTS]),
        ):
            with self.subTest(path):
                self.write(path)
                self.assertEqual(self.commit(), sorted([LINT, *on_commit]))
                self.assertEqual(self.push(), sorted(on_push))

    def test_a_rename_counts_for_both_areas(self) -> None:
        self.write("rust/a.txt")
        self.git("add", "--all")
        self.git("commit", "-q", "--no-verify", "-m", "a file")
        self.git("push", "-q", "--no-verify", "origin", "HEAD:refs/heads/main")
        (self.root / "dotnet").mkdir()
        self.git("mv", "rust/a.txt", "dotnet/a.txt")
        self.assertEqual(self.commit(), sorted([LINT, RUST, DOTNET]))
        self.assertEqual(self.push(), sorted([RUST_TESTS, DOTNET_TESTS]))

    def test_every_pushed_branch_counts(self) -> None:
        start = self.git("rev-parse", "HEAD")
        for branch, path in (("one", "rust/a.rs"), ("two", "dotnet/A.cs")):
            self.git("checkout", "-q", "-b", branch, start)
            self.write(path)
            self.commit()
        self.assertEqual(self.push("one", "two"), sorted([RUST_TESTS, DOTNET_TESTS]))

    def test_every_pushed_commit_counts(self) -> None:
        for path in ("rust/a.rs", "dotnet/A.cs"):
            self.write(path)
            self.commit()
        self.assertEqual(self.push(), sorted([RUST_TESTS, DOTNET_TESTS]))

    def merge_a_pushed_branch(self) -> None:
        """Start a merge of a branch that touches Rust and that the remote has, and don't commit it yet."""
        self.git("checkout", "-q", "-b", "other")
        self.write("rust/a.rs")
        self.commit()
        self.push("other")
        self.git("checkout", "-q", "-b", "here", "HEAD~1")
        self.write("notes.txt")
        self.commit()
        self.push("here")
        self.git("merge", "-q", "--no-commit", "other")

    def test_a_merge_of_pushed_commits_starts_nothing(self) -> None:
        self.merge_a_pushed_branch()
        self.git("commit", "-q", "--no-verify", "-m", "merge")
        self.assertEqual(self.push("here"), [])

    def test_an_edit_made_in_a_merge_counts(self) -> None:
        self.merge_a_pushed_branch()
        (self.root / "rust/a.rs").write_text("edited in the merge\n", encoding="utf-8")
        self.git("commit", "-q", "--no-verify", "-a", "-m", "merge")
        self.assertEqual(self.push("here"), [RUST_TESTS])

    def test_an_edit_that_is_not_staged_starts_nothing(self) -> None:
        self.write("rust/a.rs")
        self.commit()
        (self.root / "rust/a.rs").write_text("edited\n", encoding="utf-8")
        self.write("notes.txt")
        self.git("add", "notes.txt")
        self.git("commit", "-q", "-m", "change")
        self.assertEqual(self.calls(), [LINT])

    def test_nothing_to_check_starts_nothing(self) -> None:
        self.assertEqual(self.commit("--allow-empty"), [])
        self.git("push", "-q", "--no-verify", "origin", "HEAD:refs/heads/old")
        self.assertEqual(self.push(":refs/heads/old"), [])

    def test_odd_file_names_count(self) -> None:
        # The second word of "a dotnet/b" would count as .NET if a name were split at its space.
        names = ["a b", "a dotnet/b", "\u00fcn\u00ef \u6587"]
        if os.name != "nt":  # not allowed in a Windows file name
            names += ['say "a"', "a\\b"]
        for name in names:
            with self.subTest(name):
                self.write(f"rust/{name}.rs", f"{name}.md")
                self.assertEqual(self.commit(), sorted([LINT, LINKS, RUST]))
                self.assertEqual(self.push(), [RUST_TESTS])

    def test_a_failing_check_stops_git(self) -> None:
        self.write("rust/a.rs", "dotnet/A.cs", "spikes/A.cs", "a.md")
        self.git("add", "--all")
        checks = [LINT, LINKS, RUST, DOTNET, SPIKES]
        for check in checks:
            with self.subTest(check):
                self.assert_commit_stops(checks, FAILING=check)
        self.commit()
        for check in (RUST_TESTS, DOTNET_TESTS):
            with self.subTest(check):
                self.assert_push_stops([RUST_TESTS, DOTNET_TESTS], FAILING=check)

    def test_a_broken_pattern_stops_git_before_any_check(self) -> None:
        self.write("rust/a.rs", "dotnet/A.cs", "spikes/A.cs", "a.md")
        self.git("add", "--all")
        self.break_each_pattern("pre-commit", self.assert_commit_stops)
        self.git("commit", "-q", "--no-verify", "-m", "change")
        self.break_each_pattern("pre-push", self.assert_push_stops)

    def break_each_pattern(self, name: str, assert_stops) -> None:
        hook = self.root / ".githooks" / name
        text = hook.read_text(encoding="utf-8")
        patterns = list(PATTERN.finditer(text))
        self.assertGreater(len(patterns), 0)
        self.assertEqual(len(patterns), text.count("| touche"), "the test has to find every pattern of the hook")
        for pattern in patterns:
            with self.subTest(hook=name, pattern=pattern[0]):
                hook.write_text(f"{text[: pattern.start()]}'('{text[pattern.end() :]}", encoding="utf-8", newline="\n")
                assert_stops([])
        hook.write_text(text, encoding="utf-8", newline="\n")

    def test_a_broken_pattern_gives_one_message(self) -> None:
        # More paths than a pipe holds, and a closed pipe is an error, not a signal: printf then fails if
        # nothing reads the paths that grep left.
        script = """trap '' PIPE
            . .githooks/lib/areas.sh
            paths=$(awk 'BEGIN { while (n++ < 20000) print "docs/a.md" }')
            printf '%s\\n' "$paths" | touched '('"""
        result = self.run_git("-c", f"alias.broken-pattern=!{script}", "broken-pattern")
        self.assertNotEqual(result.returncode, 0)
        self.assertIn("grep", result.stdout)
        self.assertNotIn("printf", result.stdout)

    def test_a_failed_list_of_files_stops_git_before_any_check(self) -> None:
        self.write("rust/a.rs", "dotnet/A.cs")
        self.git("add", "--all")
        # Both hooks read this file before they ask git for the files, and after that git fails for them.
        with (self.root / ".githooks/lib/areas.sh").open("a", encoding="utf-8", newline="\n") as areas:
            areas.write("git() { return 128; }\n")
        self.assert_commit_stops([])
        self.git("commit", "-q", "--no-verify", "-m", "change")
        self.assert_push_stops([])


if __name__ == "__main__":
    unittest.main()
