#!/bin/sh
# Which parts of the repository a list of paths touches. Shared by the git hooks and
# the CI workflow, so local checks and CI agree on what a change needs.
#
#   set -eu
#   . .githooks/lib/areas.sh
#   PATHS=$(git_paths diff -z --name-only --no-renames HEAD^1 HEAD)
#   rust=$(printf '%s\n' "$PATHS" | touched "$RUST_CODE")  # true, false, or stop on an error
#
# Paths are relative to the repository root, one per line. git_paths takes them from git's -z
# output, which no quoting changes, so a name with a double quote, a backslash or a character
# outside ASCII matches the patterns as written. A name that contains a newline is out of scope:
# it would be read as two paths.

# The variables below are read by the scripts that source this file.
# shellcheck disable=SC2034

# Rust sources, toolchain and Rust-only configuration.
RUST_CODE='^(rust/|\.cargo/|rust-toolchain\.toml$|rustfmt\.toml$|clippy\.toml$|deny\.toml$|just/rust\.just$)'

# .NET sources, SDK pin, package sources, tool manifest and formatting configuration, and the
# C# contributor tools in tools/, so that the .NET format check covers them.
DOTNET_CODE='^(dotnet/|tools/.*\.cs$|global\.json$|NuGet\.Config$|\.config/dotnet-tools\.json$|\.editorconfig$|\.csharpier[a-z]*(\.[a-z]+)?$|\.fantomasignore$|just/dotnet\.just$|docs/site/Spruit\.Docs\.Tests/|docs/site/(Directory\.(Build|Packages)\.props|\.editorconfig)$)'

# Spike code, held to the lighter checks in spikes/README.md. It is outside the Rust workspace
# and the .NET solution, so a change here runs neither library's jobs, only the spikes job.
SPIKES='^(spikes/|just/spikes\.just$|just/dotnet\.just$)'

# The .NET configuration that the spike probe shares with the library: the SDK pin, package
# sources, local tools and formatting settings. A change here runs the spikes job too.
DOTNET_CONFIG='^(global\.json|NuGet\.Config|\.config/dotnet-tools\.json|\.editorconfig|\.csharpier[a-z]*(\.[a-z]+)?)$'

# What the documentation site is built from: its pages, the code that the API reference comes from,
# and the shared build inputs of the docs tests, rustdoc and that reference. Only the Docs workflow
# (pages.yml) uses it. Its list of paths for pushes to main has the same entries, except this file.
DOCS_SITE='^(assets/|docs/|spec/|dotnet/(src|samples)/|rust/(crates|samples)/|testdata/samples/|just/|tools/tasks\.cs$|\.github/workflows/pages\.yml$|\.githooks/lib/areas\.sh$|global\.json$|NuGet\.Config$|\.editorconfig$|dotnet/Directory\.(Build|Packages)\.props$|rust/Cargo\.(toml|lock)$|rust-toolchain\.toml$|\.cargo/config\.toml$|justfile$)'

# Inputs that both implementations' tests read, and the files that drive the checks.
# A change here runs both languages' tests.
SHARED='^(spec/|testdata/|justfile$|\.github/workflows/ci\.yml$|\.githooks/lib/areas\.sh$)'

# git_paths ARGS...: run `git ARGS...`, whose arguments include -z, and print the paths it lists
# one per line. Fails if git fails, so that a failed listing never reads as "nothing changed". The
# output passes through a file because sh has no pipefail to report git's status from a pipe.
git_paths() {
    _git_paths_file=$(mktemp) || return 1
    if git "$@" >"$_git_paths_file"; then
        # LC_ALL=C: BSD tr rejects bytes that are not valid in the locale's encoding, and a
        # path may hold any bytes.
        LC_ALL=C tr '\000' '\n' <"$_git_paths_file"
        _git_paths_status=$?
    else
        _git_paths_status=1
    fi
    rm -f "$_git_paths_file"
    return "$_git_paths_status"
}

# touches REGEX: succeed if any path on stdin matches REGEX.
# grep reads all of stdin rather than stopping at the first match (as `grep -q` would): a
# producer still writing into the pipe would otherwise die of SIGPIPE, and under `pipefail`
# the pipeline would fail even though a path matched.
touches() {
    grep -E -- "$1" >/dev/null
}

# touched REGEX: print true if any path on stdin matches REGEX, and false if none does. Fails if grep
# fails, for example on a broken REGEX, so that an error never reads as "not touched". The hooks and
# CI use it.
touched() {
    _touched_status=0
    touches "$1" || _touched_status=$?
    case "$_touched_status" in
        0) echo true ;;
        1) echo false ;;
        *)
            # Read what grep left, or the program that writes the list can fail too, with a message of its own.
            cat >/dev/null
            return "$_touched_status"
            ;;
    esac
}
