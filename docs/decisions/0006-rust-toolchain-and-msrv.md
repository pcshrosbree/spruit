# 0006. Rust toolchain and minimum supported version

- **Status:** Accepted
- **Date:** 2026-12-16
- **Deciders:** Peter Shrosbree

## Context

Local builds and CI must use the same compiler. Otherwise a lint or formatting change in a new
compiler release fails CI, and nobody can see why locally.

Separately, a published crate declares the oldest Rust it supports in `rust-version`: its
minimum supported Rust version, or MSRV. Users on older compilers then get a clear error rather
than a confusing build failure.

On 16 December 2026 the latest stable Rust is 1.100.1.

## Decision

- **Toolchain:** `rust-toolchain.toml` pins `1.100.1`, with `rustfmt`, `clippy`, `rust-src`
  and `llvm-tools-preview`. Raising it is a deliberate change, made and reviewed on its own.
- **Edition:** 2024.
- **MSRV:** `rust-version = "1.100"` on every crate, set once in the workspace.
- Until the first release, the MSRV follows the pinned toolchain (`1.100` for the pinned
  `1.100.1`).
- Before the first release, decide the MSRV policy (for example, two minor releases behind the
  latest stable release) and add a CI job that builds on the MSRV.

## Consequences

- Everyone builds with the same compiler and lints.
- Until the policy is set, users of the crates need a current compiler. No one is affected yet,
  because no crate has been published.
