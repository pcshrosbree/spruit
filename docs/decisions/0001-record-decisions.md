# 0001. Record design decisions

- **Status:** Accepted
- **Date:** 2026-12-16
- **Deciders:** Peter Shrosbree

## Context

Spruit's design rests on a small set of invariants (the seam check, gap items, the
deterministic merge, fencing) and on choices that two implementations, .NET and Rust, must make
the same way. A choice that lives only in a chat, a pull request thread or someone's memory is
lost the next time the question comes up, and the two implementations drift.

## Decision

Every design decision that a later contributor could reasonably question goes in a numbered
decision record in `docs/decisions/`, using [the template](0000-template.md). The issue that
prompted a decision links to its record, and the record links back.

- Records are numbered in order, `NNNN-short-title.md`, and never renumbered.
- A record starts as **Proposed**. It becomes **Accepted** when the maintainer agrees to it.
- An accepted record is not rewritten. To change a decision, write a new record that
  **supersedes** the old one, and mark the old one **Superseded by NNNN**.
- [The index](README.md) lists every record and its status.

## Consequences

- The reasoning behind a choice survives the people and conversations that made it.
- Writing a record takes time. Implementation details that do not change behaviour or an
  interface do not need one.
