# Spruit: guide for coding agents

> *Read the invariants before you change behaviour; they are design decisions. Build
> and test with `just` from the repository root, and load the language skill before you write
> or review code. Never weaken a test to make it pass. Push, open pull requests or create
> issues only when the person you are working for asks you to.*

This file is for AI coding agents working in this repository. `CLAUDE.md` imports it, so
Claude Code and other agents read the same text. The rules here are the rules that
[CONTRIBUTING.md](CONTRIBUTING.md) sets for every contributor, condensed, plus a few for agents
alone, such as pushing, opening pull requests or creating issues only when asked.

## Project overview

Spruit is a client library for .NET and Rust that presents each Azure Event Hubs partition as
one continuous stream of events. Old events are read from Event Hubs Capture blobs (Avro files
in Azure Storage), recent ones from the hub over AMQP 1.0, and the switch between the two is
automatic; each switch yields a mode-change item, which a consumer may ignore. The
design is in [docs/design/](docs/design/README.md); read
[the invariants](docs/design/invariants.md) before changing behaviour, and the
[decision records](docs/decisions/README.md) before changing a settled choice.

Three layers; only the bottom one knows about Event Hubs:

```text
Adapters     F# · Rx · Trill (.NET)                       Arrow (Rust)
Core         stream items · partition groups · merge · coordinator · checkpoints
Connector    Event Hubs hybrid reader: file reader, live reader, seam logic (the switch between files and live)
```

## Rules that are design decisions

The [invariants](docs/design/invariants.md) are design decisions. Changing one, or working around one,
needs the maintainer's agreement and a decision record; it is never an implementation detail.
The ones most easily broken by accident:

- Within one history of a partition, sequence numbers increase but may have holes. Never check
  continuity with `last + 1`, except in the two cases that invariant 3 names.
- No break that the reader notices is silent. If its checks cannot establish continuity where
  the stream goes on, it delivers a gap item, or the stream ends with an error.
- Every buffer is bounded. A slow consumer stalls the reader; the reader never grows memory without
  bound or drops events.
- The merge order is merge time (the greatest enqueued time so far in the partition), then
  source id, then sequence number. In a group set to carry on through a stall, a *release time*
  that can be later takes the merge time's place ([decision 0033](docs/decisions/0033-a-group-that-carries-on.md)).
  Watermarks decide when an event is released, never the order.
- Do not design or publish the connector interface until a second connector exists.
- The .NET and Rust implementations must produce identical item streams from the same inputs,
  except where the specification states a freedom, such as the order across sources of some
  mode changes and gap items in a merged stream ([the merge rules](spec/merge.md#golden-merge-cases)).
  A behaviour change includes its change to `spec/` and `testdata/`. A change to a rule or a golden case
  lands in the same commit as the changes needed in every implementation that already has the behaviour. Rules and golden data for behaviour that neither has yet may land before the code
  ([decision 0068](docs/decisions/0068-the-reader-is-built-part-by-part.md)).

## Build and test

Run everything through `just` from the repository root:

```sh
just check          # repo-check, rust-check and dotnet-check
just rust-check     # Rust only
just dotnet-check   # .NET only
just lint           # repository lints: typos, markdown, shell, spikes' Python, workflows, brand
just links          # local links and anchors in Markdown
just --list         # every recipe
```

- `just check` does not run everything CI runs. CI also runs `just links`, the documentation
  site's checks, coverage, CodeQL, the optimised Rust tests (`just rust-test-release`), the fuzz
  targets over fixed inputs, and the Rust and .NET jobs on Windows and macOS; see [CONTRIBUTING.md](CONTRIBUTING.md#everyday-commands).
- `cargo nextest` does not run doctests. `just rust-test` runs nextest, then the doctests.
- The .NET tests run on Microsoft.Testing.Platform, not VSTest. Pass test-framework options
  after `--`. See [the .NET guide](docs/contributing/dotnet.md).

## Coding rules

- Load the language skill before you write or review code: `spruit-rust-coding` for Rust,
  `spruit-csharp-coding` for C#, `spruit-fsharp-coding` for F#. The full rules are in
  [docs/contributing/](docs/contributing/).
- Public items carry doc comments. Comments explain *why*, describe the code as it is now, and
  never narrate history. History belongs in commits, pull requests and decision records.
- LF line endings everywhere. Every fenced code block names its language.
- Add an abstraction or seam only for a present need, with the test that uses it in the same
  change. A seam here is a place where behaviour can be substituted; it is unrelated to the
  seam between files and live.

## Requests

- The reader's rules do no I/O and read no clock. They are told what arrived and what time it is.
- Every request to the outside goes through the one place where a layer for faults can stand. Do not call the client library from anywhere else.
- The layer for faults only decides: go ahead, wait, refuse, or send the request and lose its reply. The code through which the answer passes stays in one place, and as short as it is.

This is for requests, and not for code that runs for each event.

## Testing

- Tests exist to find bugs. Never skip, filter out, ignore or weaken a test to make a commit,
  push or CI run pass. If a test fails, fix the cause.
- A passing test you wrote yourself is not evidence that a guard works. Show the test can fail:
  temporarily remove the guard and confirm the test catches it. Each test case should isolate
  one guard.
- Use property tests for invariants: `proptest` in Rust, `CsCheck` in .NET.
- When a plan prescribes an order of steps (for example red, then green), follow it exactly.
- See [docs/contributing/testing.md](docs/contributing/testing.md) for layout, golden data and
  coverage.

## Git and commits

- Work on a short-lived branch from `main`, never on `main` itself.
- Commit messages follow [the git workflow guide](docs/contributing/git-workflow.md).
- Commits use the contributor's own git identity, as configured in git. Do not override it
  with `--author`, `-c user.email=…` or `GIT_AUTHOR_*` variables.
- Commits and pull requests carry no "generated by" notes and no `Co-Authored-By` trailers.
- Push, open pull requests or create issues only when the person you are working for asks
  you to.

## Decisions and documentation

- Design decisions go in [docs/decisions/](docs/decisions/README.md) as numbered records,
  linked from the issue that prompted them. An accepted record is superseded, never rewritten.
- Brand assets in [assets/](assets/README.md) are never altered, redrawn or recoloured.
  If an asset is missing, say so; do not make one. `just repo-check` checks the assets there
  against `assets/MANIFEST.tsv`.
- Check a dependency's licence against [decision 0003](docs/decisions/0003-licensing.md) before
  adding it. Spruit's own licence is MIT for `dotnet/` and MIT OR Apache-2.0 for everything
  else, except third-party material that keeps its own licence (the IBM Plex fonts, the code
  of conduct and the decompressor adapted from miniz_oxide; see the README).
- Contributions to `dotnet/` are MIT only. Do not copy code from `dotnet/` into `rust/` or another
  area licensed under MIT OR Apache-2.0 unless every part of it, later changes included, is also
  licensed under Apache-2.0 by whoever holds its rights.
- Before adapting code from another project, check that its licence allows it in the area it goes
  into. Keep every notice its licence requires you to keep (copyright, patent, trademark and
  attribution notices) and a copy of its licence, and mark what you changed.
