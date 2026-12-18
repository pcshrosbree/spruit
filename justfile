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

# CI runs more than this recipe: links, the docs site, the spikes' C# checks, coverage and
# CodeQL (CONTRIBUTING.md).
# Run the repository lints, then every Rust and .NET format check, lint, build and test.
check: repo-check rust-check dotnet-check
