# 0004. Coding conventions, tooling and workflow

- **Status:** Accepted
- **Date:** 2026-12-16
- **Deciders:** Peter Shrosbree

## Context

Spruit needs settled conventions for C#, F# and Rust from its first commit: formatting, lints,
naming, test layout, coverage, commit messages, signing and CI. The maintainer already uses a
mature set of conventions in an earlier private .NET and Rust project, and does not want new
ones invented.

## Decision

- Spruit adopts that project's conventions for formatting, lints, naming, test layout,
  coverage, the development container, commit messages and commit signing, adapted to a small
  public library. Only conventions are taken. No code or other content comes from that
  project.
- Conventions that exist only because of that project's scale or domain are left out.
- The conventions are written down in `docs/contributing/`, in tool configuration at the
  repository root and in `rust/` and `dotnet/`, and in the agent skills in `.claude/skills/`.
- [`just`](https://github.com/casey/just) is the task runner. The root `justfile` imports one
  fragment per area from `just/`, and CI calls the same recipes that developers run locally.
- CI runs on GitHub Actions.
- Every tool, package and action is pinned to its latest stable release when it is added, and
  Dependabot keeps the pins current.

## Consequences

- Contributors get the same checks locally, in the git hooks and in CI.
- The conventions are Spruit's own from now on. A later change needs its own decision record,
  not a reference to the other project.
