# 0004. Coding conventions, tooling and workflow

- **Status:** Superseded by [0020](0020-conventions-signing-and-one-language-changes.md)
- **Date:** 2026-12-16
- **Deciders:** Peter Shrosbree

## Context

Spruit needs settled conventions for C#, F# and Rust from its first commit: formatting, lints,
naming, test layout, coverage, commit messages, commit signing and CI. Conventions that are
written down and enforced by tools from the start cost less than conventions agreed piecemeal
in review, and they let contributors and coding agents check their own work before a reviewer
does.

## Decision

- Spruit adopts a full set of conventions for formatting, lints, naming, test layout,
  coverage, commit messages and commit signing, sized for a small public library.
- The conventions are written down in three places:
  - the contributor guides in `docs/contributing/`;
  - the tool configuration at the repository root and in `rust/` and `dotnet/`;
  - the agent skills (instructions for coding agents) in `.claude/skills/`.
- [`just`](https://github.com/casey/just) is the task runner. The root `justfile` imports one
  file of recipes per area from `just/`. CI calls the same recipes that developers run locally.
- CI runs on GitHub Actions.
- Every tool, package and action is pinned to its latest stable release when it is added.
  Dependabot keeps the action pins, the Cargo and NuGet packages, the .NET tool manifests and
  the .NET SDK pin current. The Rust toolchain and the tool versions written into the workflows
  are updated by hand.

## Consequences

- Contributors get the same checks when they run them directly, in the git hooks and in CI.
- A later change to a convention needs its own decision record.
