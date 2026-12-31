# 0020. Coding conventions, tooling and workflow, with optional signing for contributors

- **Status:** Superseded in part by [0068](0068-the-reader-is-built-part-by-part.md) and [0187](0187-before-a-switch-after-a-stall-calls-events-lost.md)
- **Date:** 2026-12-18
- **Deciders:** Peter Shrosbree
- **Issue:** [#9](https://github.com/pcshrosbree/spruit/issues/9)
- **Supersedes:** [0004](0004-conventions.md)

## Context

Spruit needs settled conventions for C#, F# and Rust: formatting, lints, naming, test layout,
coverage, commit messages, commit signing and CI. Conventions that are written down and enforced by
tools from the start cost less than conventions agreed piecemeal in review, and they let
contributors and coding agents check their own work before a reviewer does.

[Decision 0004](0004-conventions.md) set those conventions and says that a later change to a
convention needs its own record. Two conventions need changing. This record
restates every part of 0004 that still holds, with the two changes, so that a reader needs this record
alone.

- **Signing.** Until this record, the git workflow guide said that contributors should sign their
  commits and that reviewers check GitHub's *Verified* badge. Nothing enforced either: the hooks
  do not check signatures, and the ruleset on `main` does not require signed commits. Asking for
  signatures puts a set-up step in front of a first contribution and adds nothing that review
  needs: a pull request is squash-merged, and GitHub signs the commit it creates on `main`.
- **One-language contributors.** From stage 3 of the [roadmap](../../ROADMAP.md), a change to
  `spec/` or `testdata/` must land with both implementations in one pull request, so that `main`
  never holds a specification that one implementation does not follow. A contributor who works in
  only one language cannot meet that alone.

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
- **Signing.** Maintainers sign every commit and every tag. Contributors are welcome to sign their
  commits, with GPG or SSH, but need not, and review does not check contributors' signatures.
- **One-language contributors.** A contributor who works in one language and changes `spec/` or
  `testdata/` opens the pull request as a draft, with their implementation, and says so in its
  description. A maintainer or another contributor adds the other implementation to the same pull
  request before it leaves draft; a draft opened from a fork keeps GitHub's "Allow edits by
  maintainers" on, so that a maintainer can add it. Both implementations still land in one commit.
  The first specification, written before any implementation exists, is the one exception
  (roadmap, stage 2). This rule may be revised before stage 3 starts.

## Consequences

- Contributors get the same checks when they run them directly, in the git hooks and in CI.
- A first contribution needs no signing set-up. The commits on `main` stay signed, because GitHub
  signs each squash merge.
- A one-language behaviour change can wait in draft until someone writes the other implementation.
  That wait is the cost of never letting the two implementations diverge on `main`.
- A later change to a convention needs its own decision record.

## References

- [Decision 0004](0004-conventions.md): the record this one supersedes.
- [Git workflow](../contributing/git-workflow.md): the guide that carries the signing and
  one-language rules.
