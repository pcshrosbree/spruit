# Spruit task runner. Each area's recipes live in just/<area>.just; CI calls the same recipes.
# Run `just --list` to see them all.

set shell := ["bash", "-euo", "pipefail", "-c"]
set windows-shell := ["pwsh", "-NoLogo", "-NoProfile", "-Command"]

import 'just/repo.just'
import 'just/rust.just'
import 'just/dotnet.just'
import 'just/docs.just'

# List every recipe.
default:
    @just --list

# Run every format check, lint, build and test, both languages.
check: repo-check rust-check dotnet-check
