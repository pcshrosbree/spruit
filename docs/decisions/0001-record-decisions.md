# 0001. Record design decisions

- **Status:** Accepted
- **Date:** 2026-12-16
- **Deciders:** Peter Shrosbree

## Context

Spruit's design rests on a small set of [invariants](../design/invariants.md), such as the seam
check, gap items and the deterministic merge, and on rules such as fencing
([decision 0016](0016-groups-are-the-unit-of-assignment.md)). It also rests on choices that
the two implementations, .NET and Rust, must make the same way. A choice that lives only in a chat, a
pull request thread or someone's memory is lost the next time the question comes up. The two
implementations then drift.

## Decision

Every design decision that a later contributor could reasonably question goes in a numbered
decision record in `docs/decisions/`, using [the template](0000-template.md). When an issue
prompted the decision, the issue links to its record and the record links back.

- Records are numbered in order and never renumbered. Each file is named
  `NNNN-short-title.md`.
- A record starts as **Proposed**. It becomes **Accepted** when the maintainer agrees to it.
- An accepted record is not rewritten. To change a decision, write a new record that
  **supersedes** the old one, and mark the old one **Superseded by NNNN**, where NNNN is the new
  record's number.
- [The index](README.md) lists every record and its status.

## Consequences

- The reasoning behind a choice stays on record after the conversations that produced it have
  ended and the people in them have moved on.
- Writing a record takes time. Implementation details that do not change behaviour or an
  interface do not need one.
