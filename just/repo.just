# Repository-wide checks: spelling, Markdown, shell scripts, workflows, links and git hooks.
# Imported by the root justfile. Every recipe runs from the repository root.
#
# A missing tool is skipped with a warning on a contributor's machine and is an error
# when the CI environment variable is set, because CI installs every tool. So a green
# in CI means every check ran; a local green means every installed check ran.

# Lint the repository: typos, markdownlint, shellcheck, and actionlint when present
[group('repo')]
lint:
    #!/usr/bin/env bash
    set -euo pipefail
    cd "$(git rev-parse --show-toplevel)"
    failed=0
    have() {
        if command -v "$1" >/dev/null 2>&1; then return 0; fi
        if [ -n "${CI:-}" ]; then
            echo "ERROR: $1 not found; CI requires it." >&2
            failed=1
        else
            echo "WARN: $1 not found; skipping it. Install: $2" >&2
        fi
        return 1
    }
    # Existing files that match the pathspecs: tracked or untracked, never ignored.
    collect() {
        found=()
        while IFS= read -r -d '' f; do
            if [ -f "$f" ]; then found+=("$f"); fi
        done < <(git ls-files -z -co --exclude-standard -- "$@")
    }

    if have typos "cargo install typos-cli --locked"; then
        echo "== typos"
        typos || failed=1
    fi

    if have markdownlint "npm install --global markdownlint-cli"; then
        collect '*.md'
        if [ "${#found[@]}" -gt 0 ]; then
            echo "== markdownlint (${#found[@]} files)"
            markdownlint --config .markdownlint.json -- "${found[@]}" || failed=1
        fi
    fi

    if have shellcheck "https://github.com/koalaman/shellcheck#installing"; then
        collect '*.sh' '.githooks/*' 'tools/*' 'scripts/*'
        scripts=()
        if [ "${#found[@]}" -gt 0 ]; then
            for f in "${found[@]}"; do
                # .sh files, plus other scripts with an sh or bash shebang.
                first=""
                IFS= read -r first < "$f" || true
                if [[ "$f" == *.sh ]] || [[ "$first" =~ ^\#!.*[/\ ](bash|sh)([[:space:]]|$) ]]; then
                    scripts+=("$f")
                fi
            done
        fi
        if [ "${#scripts[@]}" -gt 0 ]; then
            echo "== shellcheck (${#scripts[@]} files)"
            shellcheck --severity=warning -- "${scripts[@]}" || failed=1
        fi
    fi

    if [ -d .github/workflows ] && have actionlint "https://github.com/rhysd/actionlint#quick-start"; then
        echo "== actionlint"
        actionlint || failed=1
    fi

    if [ "$failed" -ne 0 ]; then
        echo "lint: FAILED" >&2
        exit 1
    fi
    echo "lint: passed"

# Check Markdown links: local files and anchors only, or `just links online` to fetch URLs too
[group('repo')]
links mode="offline":
    #!/usr/bin/env bash
    set -euo pipefail
    cd "$(git rev-parse --show-toplevel)"
    case "{{ mode }}" in
        offline) args=(--offline) ;;
        online) args=() ;;
        *) echo "usage: just links [offline|online]" >&2; exit 2 ;;
    esac
    if ! command -v lychee >/dev/null 2>&1; then
        if [ -n "${CI:-}" ]; then
            echo "ERROR: lychee not found; CI requires it." >&2
            exit 1
        fi
        echo "WARN: lychee not found; skipping. Install: cargo install lychee --locked" >&2
        exit 0
    fi
    found=()
    while IFS= read -r -d '' f; do
        if [ -f "$f" ]; then found+=("$f"); fi
    done < <(git ls-files -z -co --exclude-standard -- '*.md')
    if [ "${#found[@]}" -eq 0 ]; then
        echo "links: no Markdown files"
        exit 0
    fi
    lychee --config lychee.toml --no-progress --root-dir "$PWD" ${args[@]+"${args[@]}"} -- "${found[@]}"

# Use the repository's git hooks (.githooks) in this clone
[group('repo')]
hooks-install:
    git config core.hooksPath .githooks
    @echo "Git hooks installed: core.hooksPath = .githooks"

# Every repository-wide check (currently the same as lint)
[group('repo')]
repo-check: lint
