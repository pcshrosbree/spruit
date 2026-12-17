#!/bin/sh
# Which parts of the repository a list of paths touches. Shared by the git hooks and
# the CI workflow, so local checks and CI agree on what a change needs.
#
#   . .githooks/lib/areas.sh
#   printf '%s\n' "$PATHS" | touches "$RUST_CODE"
#
# Paths are relative to the repository root, one per line, as git prints them.

# The variables below are read by the scripts that source this file.
# shellcheck disable=SC2034

# Rust sources, toolchain and Rust-only configuration.
RUST_CODE='^(rust/|\.cargo/|rust-toolchain\.toml$|rustfmt\.toml$|clippy\.toml$|deny\.toml$|just/rust\.just$)'

# .NET sources, SDK pin, package sources, tool manifest and formatting configuration.
DOTNET_CODE='^(dotnet/|global\.json$|NuGet\.Config$|\.config/dotnet-tools\.json$|\.editorconfig$|\.csharpier[a-z]*(\.[a-z]+)?$|\.fantomasignore$|just/dotnet\.just$)'

# Inputs that both implementations' tests read, and the files that drive the checks.
# A change here runs both languages' tests.
SHARED='^(spec/|testdata/|justfile$|\.github/workflows/ci\.yml$|\.githooks/lib/areas\.sh$)'

# touches REGEX: succeed if any path on stdin matches REGEX.
touches() {
    grep -Eq "$1"
}
