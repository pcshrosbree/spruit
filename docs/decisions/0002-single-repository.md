# 0002. One repository for both implementations

- **Status:** Accepted
- **Date:** 2026-12-16
- **Deciders:** Peter Shrosbree

## Context

Spruit is implemented twice, in .NET and in Rust, and the two must produce identical item
streams from the same inputs. The specification and the golden test data are the source of
truth for both.

## Decision

Spruit lives in one public GitHub repository that holds both implementations:

```text
spec/             event model, stream items, seam and merge rules
testdata/         golden capture blobs, recorded AMQP messages, expected outputs
dotnet/           .NET and F# packages and their tests
rust/             Rust crates and their tests
tools/            capture inspector, event generator, benchmark harness
docs/decisions/   decision records
docs/brand/       logo, palette and documentation icons
```

- A change to the specification and to both implementations lands as one commit.
- Cross-implementation tests run in one CI workflow.
- One issue tracker, one GitHub Project and one documentation site serve both.
- NuGet packages and crates are still tagged and versioned independently.

## Consequences

- The specification, the test data and both implementations cannot drift apart unnoticed.
- Contributors to either language see the other's changes. CI uses path filters, so a change to
  one language does not run the other language's jobs unless shared material changed.
- Split the repository only if ownership or consumers diverge.

## Open

Where the Trill and Ferrill adapters live is undecided. They depend on code in other
repositories.
