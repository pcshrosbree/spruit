#!/bin/sh
# The repository checks. The git hooks run this script, and so does every recipe in
# just/repo.just, through a git alias: git runs an alias that starts with `!` with its own sh on
# every platform, so the checks need no Bash on Windows. They need a git clone, because the file
# lists come from git.
#
#   sh .githooks/lib/repo-check.sh lint            all eight below
#   sh .githooks/lib/repo-check.sh typos           spelling
#   sh .githooks/lib/repo-check.sh markdown        Markdown style
#   sh .githooks/lib/repo-check.sh shell           shell scripts
#   sh .githooks/lib/repo-check.sh python          Python under spikes/ (ruff)
#   sh .githooks/lib/repo-check.sh suppressions    each suppression in C# names its rule and a reason
#   sh .githooks/lib/repo-check.sh actions         GitHub workflows
#   sh .githooks/lib/repo-check.sh brand           assets/ against its manifest and the brand rules
#   sh .githooks/lib/repo-check.sh models          the tests of tools/models/check.py, which need no Java
#   sh .githooks/lib/repo-check.sh links [online]  local links and anchors; online fetches URLs too
#   sh .githooks/lib/repo-check.sh hooks           the tests of the git hooks; not in lint, which runs before every commit
#
# The file lists come from git, so every ignore source applies. A missing tool is skipped with a
# warning on a contributor's machine and is an error when the CI environment variable is set (to
# anything but false or 0), because CI installs every tool. So a green in CI means every check
# ran; a local green means every installed check ran.

set -eu
top=$(git rev-parse --show-toplevel)
cd "$top"

failed=0

# File lists stay NUL-delimited from git to the tool, so that no name is quoted, split, lost or
# read as an option; they pass through files here because a shell variable cannot hold a NUL.
tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT
trap 'exit 1' HUP INT TERM

in_ci() {
    case "${CI:-}" in
        "" | false | 0) return 1 ;;
        *) return 0 ;;
    esac
}

# have TOOL INSTALL: succeed if TOOL is on PATH; otherwise warn, or fail in CI.
have() {
    if command -v "$1" >/dev/null 2>&1; then
        return 0
    fi
    if in_ci; then
        echo "ERROR: $1 not found; CI requires it." >&2
        failed=1
    else
        echo "WARN: $1 not found; skipping it. Install: $2" >&2
    fi
    return 1
}

# git_files PATHSPEC...: write to $tmp/files the existing files that git does not ignore, tracked
# or untracked, each ended by a NUL. Git applies every ignore source: the .gitignore files,
# .git/info/exclude and the contributor's global excludes, which a tool's own --ignore-path option
# would not. Fails if git fails, so that a failed listing is never an empty, passing check.
git_files() {
    if ! git ls-files -z -co --exclude-standard -- "$@" >"$tmp/listed"; then
        echo "ERROR: git ls-files failed; nothing was checked." >&2
        return 1
    fi
    # Keep the regular files that exist: a deleted file that is still tracked is listed too.
    # shellcheck disable=SC2016 # the script is for the inner sh, which expands "$f" itself
    xargs -0 sh -c 'for f do if [ -f "$f" ]; then printf "%s\000" "$f"; fi; done' sh \
        <"$tmp/listed" >"$tmp/files"
}

# count_files FILE: the number of names in FILE. LC_ALL=C, because BSD tr rejects bytes that are
# not valid in the locale's encoding, and a file name may hold any bytes.
count_files() {
    LC_ALL=C tr -cd '\000' <"$1" | wc -c | tr -d '[:space:]'
}

typos_check() {
    echo "== typos"
    typos
}

# markdown: markdownlint on every Markdown file git does not ignore.
markdown() {
    git_files '*.md' || return 1
    if [ ! -s "$tmp/files" ]; then
        echo "markdownlint: no Markdown files"
        return 0
    fi
    echo "== markdownlint ($(count_files "$tmp/files") files)"
    xargs -0 markdownlint --config .markdownlint.json -- <"$tmp/files"
}

# shell: shellcheck on every shell script git does not ignore. A script is a *.sh file, or a file
# under .githooks/, tools/ or scripts/ whose first line is an sh or bash shebang.
shell() {
    git_files '*.sh' '.githooks/*' 'tools/*' 'scripts/*' || return 1
    # shellcheck disable=SC2016 # the script is for the inner sh, which expands its variables
    if ! LC_ALL=C xargs -0 sh -c '
        for f do
            case "$f" in
                *.sh) ;;
                *) head -n 1 -- "$f" | grep -Eq "^#!.*[/ ](bash|sh)([[:space:]]|\$)" || continue ;;
            esac
            printf "%s\000" "$f"
        done' sh <"$tmp/files" >"$tmp/scripts"; then
        echo "ERROR: could not list the shell scripts; nothing was checked." >&2
        return 1
    fi
    if [ ! -s "$tmp/scripts" ]; then
        echo "shellcheck: no shell scripts"
        return 0
    fi
    echo "== shellcheck ($(count_files "$tmp/scripts") files)"
    xargs -0 shellcheck --severity=warning -- <"$tmp/scripts"
}

# python_lint: ruff's format check and lint on every Python file under spikes/ that git does not
# ignore; spikes/ruff.toml holds the settings. The brand check's Python runs under brand below.
python_lint() {
    git_files 'spikes/*.py' || return 1
    if [ ! -s "$tmp/files" ]; then
        echo "ruff: no Python files"
        return 0
    fi
    echo "== ruff ($(count_files "$tmp/files") files)"
    python_failed=0
    xargs -0 ruff format --check -- <"$tmp/files" || python_failed=1
    xargs -0 ruff check -- <"$tmp/files" || python_failed=1
    return "$python_failed"
}

# suppressions: in every C# file git does not ignore, a `#pragma warning disable` names its rules
# and gives a reason after `//`, and each SuppressMessage names its rule and has a Justification that
# is not empty. In a library, three forbidden attributes stand only where RS0030 is suppressed: the
# analyzer does not see one on a local function.
suppressions() {
    git_files '*.cs' || return 1
    if [ ! -s "$tmp/files" ]; then
        echo "suppressions: no C# files"
        return 0
    fi
    echo "== suppressions ($(count_files "$tmp/files") files)"
    LC_ALL=C xargs -0 awk -f .githooks/lib/suppressions.awk <"$tmp/files"
}

actions() {
    echo "== actionlint"
    actionlint
}

# brand: the files in assets/ against assets/MANIFEST.tsv (tools/brand/check.py); their
# contents against the brand rules, less the failures listed as known
# (tools/brand/check_assets.py); the two .ico files against the PNGs they pack
# (tools/brand/pack_favicon.py --check); then the tests of all three.
brand() {
    echo "== brand"
    brand_failed=0
    python3 -I tools/brand/check.py || brand_failed=1
    python3 -I tools/brand/check_assets.py assets --installed --git --no-info \
        --known tools/brand/known-failures.txt || brand_failed=1
    python3 -I tools/brand/pack_favicon.py assets --check || brand_failed=1
    python3 -I tools/brand/test_check.py || brand_failed=1
    python3 -I tools/brand/test_check_assets.py || brand_failed=1
    python3 -I tools/brand/test_pack_favicon.py || brand_failed=1
    return "$brand_failed"
}

# models: the tests of the program that runs the models in spec/models/. They run no model.
models() {
    echo "== models"
    python3 -I tools/models/test_check.py
}

# hooks: the tests of pre-commit and pre-push, which run in a scratch repository and start no check.
hooks() {
    echo "== hooks"
    python3 -I tools/githooks/test_hooks.py
}

# links MODE: lychee on every Markdown file git does not ignore; offline checks local files and
# anchors only, online fetches URLs too.
links() {
    case "$1" in
        offline) offline=--offline ;;
        online) offline="" ;;
    esac
    git_files '*.md' || return 1
    if [ ! -s "$tmp/files" ]; then
        echo "links: no Markdown files"
        return 0
    fi
    echo "== lychee ($(count_files "$tmp/files") files)"
    # $top, not $PWD: git gives a native path on every platform, such as C:/src/spruit on
    # Windows, where sh's $PWD would be /c/src/spruit, which lychee.exe cannot read.
    xargs -0 lychee --config lychee.toml --no-progress --root-dir "$top" ${offline:+"$offline"} -- \
        <"$tmp/files"
}

TYPOS_INSTALL="https://github.com/crate-ci/typos#install"
MARKDOWNLINT_INSTALL="npm install --global markdownlint-cli"
SHELLCHECK_INSTALL="https://github.com/koalaman/shellcheck#installing"
RUFF_INSTALL="https://docs.astral.sh/ruff/installation/"
ACTIONLINT_INSTALL="https://github.com/rhysd/actionlint#quick-start"
PYTHON_INSTALL="https://www.python.org/downloads/"
LYCHEE_INSTALL="https://lychee.cli.rs/installation/"

run_typos() { if have typos "$TYPOS_INSTALL"; then typos_check || failed=1; fi; }
run_markdown() { if have markdownlint "$MARKDOWNLINT_INSTALL"; then markdown || failed=1; fi; }
run_shell() { if have shellcheck "$SHELLCHECK_INSTALL"; then shell || failed=1; fi; }
run_python() { if have ruff "$RUFF_INSTALL"; then python_lint || failed=1; fi; }
run_suppressions() { suppressions || failed=1; }
run_brand() {
    if have python3 "$PYTHON_INSTALL" && python3_supported "the brand check"; then
        brand || failed=1
    fi
}
run_models() {
    if have python3 "$PYTHON_INSTALL" && python3_supported "the tests of tools/models/check.py"; then
        models || failed=1
    fi
}
run_hooks() {
    if have python3 "$PYTHON_INSTALL" && python3_supported "the tests of the git hooks"; then
        hooks || failed=1
    fi
}

# python3_supported WHAT: succeed if python3 runs and is 3.9 or later, which WHAT needs;
# otherwise warn, or fail in CI, as have does for a missing tool. The probe runs isolated (-I), as
# the check does, and exits 3 for an old version, so that a python3 that does not start at all is
# reported as that.
python3_supported() {
    probe=0
    python3 -I -c 'import sys; sys.exit(0 if sys.version_info >= (3, 9) else 3)' >/dev/null 2>&1 || probe=$?
    case "$probe" in
        0) return 0 ;;
        3) reason="python3 is older than 3.9" ;;
        *) reason="python3 does not run" ;;
    esac
    if in_ci; then
        echo "ERROR: $reason; CI requires Python 3.9 or later." >&2
        failed=1
    else
        echo "WARN: $reason; skipping $1. Install: $PYTHON_INSTALL" >&2
    fi
    return 1
}
run_actions() {
    if [ -d .github/workflows ] && have actionlint "$ACTIONLINT_INSTALL"; then
        actions || failed=1
    fi
}

case "${1:-}" in
    lint)
        run_typos
        run_markdown
        run_shell
        run_python
        run_suppressions
        run_actions
        run_brand
        run_models
        if [ "$failed" -ne 0 ]; then
            echo "lint: FAILED" >&2
            exit 1
        fi
        echo "lint: passed"
        ;;
    typos) run_typos; exit "$failed" ;;
    markdown) run_markdown; exit "$failed" ;;
    shell) run_shell; exit "$failed" ;;
    python) run_python; exit "$failed" ;;
    suppressions) run_suppressions; exit "$failed" ;;
    actions) run_actions; exit "$failed" ;;
    brand) run_brand; exit "$failed" ;;
    models) run_models; exit "$failed" ;;
    hooks) run_hooks; exit "$failed" ;;
    links)
        mode=${2:-offline}
        case "$mode" in
            offline | online) ;;
            *) echo "usage: just links [offline|online]" >&2; exit 2 ;;
        esac
        if have lychee "$LYCHEE_INSTALL"; then
            links "$mode" || failed=1
        fi
        exit "$failed"
        ;;
    *)
        echo "usage: sh .githooks/lib/repo-check.sh lint|typos|markdown|shell|python|suppressions|actions|brand|models|hooks|links [offline|online]" >&2
        exit 2
        ;;
esac
