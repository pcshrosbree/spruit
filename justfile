# Spruit task runner. Each area's recipes live in just/<area>.just; CI calls the same recipes.
# Run `just --list` to see them all.

set shell := ["bash", "-euo", "pipefail", "-c"]
set windows-shell := ["pwsh", "-NoLogo", "-NoProfile", "-Command"]

import 'just/repo.just'
import 'just/rust.just'
import 'just/dotnet.just'
import 'just/docs.just'
import 'just/spikes.just'

# List every recipe.
default:
    @just --list

# CI runs more than this recipe: links, the docs site, the spikes' C# checks, the optimised Rust
# tests, the dependencies of the comparisons in rust/samples, coverage and CodeQL (CONTRIBUTING.md).
# Run repo-check, rust-check and dotnet-check: the lints, format checks, builds and tests.
check: repo-check rust-check dotnet-check
