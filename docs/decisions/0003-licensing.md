# 0003. Licensing: MIT for .NET, MIT OR Apache-2.0 for Rust

- **Status:** Accepted
- **Date:** 2026-12-16
- **Deciders:** Peter Shrosbree

## Context

Spruit is open source and ships to two package ecosystems, which recommend different licences:

- **Rust.** The Rust API Guidelines (C-PERMISSIVE) recommend the dual licence
  `MIT OR Apache-2.0`, used by Rust itself and by most of the crate ecosystem. Apache-2.0 adds
  an explicit patent grant, and MIT keeps compatibility with GPL-2.0 projects.
- **.NET.** The .NET runtime, the Azure SDK for .NET and most .NET Foundation projects use the
  MIT licence alone. NuGet shows an SPDX licence expression, and `MIT` is the one .NET users
  expect.

The original plan applied `MIT OR Apache-2.0` to the whole repository. The maintainer chose
instead to follow each ecosystem's own recommendation.

## Decision

| Area | Licence | Carried by |
| --- | --- | --- |
| `dotnet/`: .NET and F# code and packages | `MIT` | `dotnet/LICENSE`; `<PackageLicenseExpression>MIT</PackageLicenseExpression>` in every packable project |
| `rust/`: Rust crates | `MIT OR Apache-2.0` | `LICENSE-MIT`, `LICENSE-APACHE`; `license = "MIT OR Apache-2.0"` in every `Cargo.toml` |
| Everything else: `spec/`, `testdata/`, `tools/`, `docs/`, CI and scripts | `MIT OR Apache-2.0` | `LICENSE-MIT`, `LICENSE-APACHE` at the root |

- Contributions to `dotnet/` are accepted under MIT. All other contributions are accepted under
  `MIT OR Apache-2.0`, in the standard Rust wording. `CONTRIBUTING.md` and the README say so.
- The shared material can be used by the .NET side under MIT, which is one of its two options.
- Check each new dependency's licence for compatibility before adding it. The Rust side
  enforces this with `cargo deny`.

## Consequences

- Each package carries the licence its users expect.
- Code cannot be copied from `rust/` into `dotnet/` without the author agreeing to MIT. Since
  `MIT OR Apache-2.0` lets anyone choose MIT, a port of Rust code into the .NET tree under MIT is
  allowed.
- GitHub reports two licences for the repository: MIT and Apache-2.0.

## Alternatives considered

- **`MIT OR Apache-2.0` everywhere.** One rule, but unusual for .NET packages, and it gives .NET
  users nothing they need.
- **MIT everywhere.** Gives up Apache-2.0's patent grant, which Rust users expect.
