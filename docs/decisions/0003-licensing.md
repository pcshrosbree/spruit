# 0003. Licensing: MIT for .NET, MIT OR Apache-2.0 for Rust

- **Status:** Accepted
- **Date:** 2026-12-16
- **Deciders:** Peter Shrosbree

## Context

Spruit is open source and targets two package ecosystems, which favour different licences:

- **Rust.** The Rust API Guidelines (guideline C-PERMISSIVE) recommend the dual licence
  `MIT OR Apache-2.0`, used by Rust itself and by most of the crate ecosystem. Apache-2.0 adds
  an explicit patent grant, and MIT keeps compatibility with GPL-2.0 projects.
- **.NET.** The .NET runtime, the Azure SDK for .NET and most .NET Foundation projects use the
  MIT licence alone. NuGet shows an SPDX licence expression, and `MIT` is the one .NET users
  expect.

The original plan applied `MIT OR Apache-2.0` to the whole repository. The maintainer chose
instead to follow each ecosystem's own preference.

## Decision

| Area | Licence | Where it is declared |
| --- | --- | --- |
| `dotnet/`: .NET and F# code and packages | `MIT` | `dotnet/LICENSE`, also packed into each NuGet package; `<PackageLicenseExpression>MIT</PackageLicenseExpression>`, set once in `dotnet/Directory.Build.props` for every packable project |
| `rust/`: Rust crates | `MIT OR Apache-2.0` | `LICENSE-MIT`, `LICENSE-APACHE` at the root, with a copy of both in each crate's folder; `license = "MIT OR Apache-2.0"` in the workspace's `rust/Cargo.toml`, which each crate inherits with `license.workspace = true` |
| Everything else: `spec/`, `testdata/`, `tools/`, `docs/`, CI and scripts | `MIT OR Apache-2.0` | `LICENSE-MIT`, `LICENSE-APACHE` at the root |

Third-party material keeps its own licence and is outside the three rows above: the IBM Plex
fonts in `docs/site/template/public/fonts/` are under the SIL Open Font License 1.1 (`OFL.txt`
beside them), and `CODE_OF_CONDUCT.md`, adapted from the Contributor Covenant 2.1, is under
CC BY 4.0.

- Contributions to `dotnet/` are accepted under MIT. All other contributions are accepted under
  `MIT OR Apache-2.0`. `CONTRIBUTING.md` and the README state these terms. For contributions
  under `MIT OR Apache-2.0`, they use the standard Rust wording.
- The .NET code can use the shared material (the "Everything else" row) under MIT, which is
  one of that material's two licence options.
- Check each new dependency's licence for compatibility before adding it. The Rust side
  enforces this check with `cargo deny`.

## Consequences

- Each package carries the licence its users expect.
- Code from `rust/` and the shared material can be reused or ported into `dotnet/` under MIT,
  because `MIT OR Apache-2.0` lets anyone choose MIT.
- GitHub reports two licences for the repository: MIT and Apache-2.0.

## Alternatives considered

- **`MIT OR Apache-2.0` everywhere.** One rule, but unusual for .NET packages, and it gives .NET
  users nothing they need.
- **MIT everywhere.** Gives up Apache-2.0's patent grant, which Rust users expect.
