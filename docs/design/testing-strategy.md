# Testing strategy

> **Status:** design; not implemented yet. How to write and run tests (layout, commands,
> golden-data rules, coverage) is in the contributor guide,
> [Testing](../contributing/testing.md). This page says what the design needs tested, and why.

Spruit has two implementations of one specification, in .NET and in Rust, and they are only
worth having if they agree. The reader switches between Capture blobs and the live hub over
AMQP. The point where it switches is the *seam*, and the reader is only worth having if the
consumer cannot see the seam. The strategy follows from these two needs.

## Golden data

Small real Capture blobs and recorded AMQP messages covering the same range of events, with
their expected outputs, checked in under [`testdata/`](../../testdata/README.md).

## Differential fidelity

Read the same range of events from Capture blobs and over AMQP. Every field of every event must
match. This is the acceptance test for the reader ([invariant 8](invariants.md),
[Fidelity](reader.md#fidelity)).

## Cross-implementation

.NET and Rust give identical item streams from the golden inputs.

## Deterministic merge

Property tests that vary when events arrive, and whether each partition is read from Capture
blobs or over AMQP, and assert that the merged output stays identical
([invariant 11](invariants.md)).

## Fault injection

- Sequence holes.
- Missing blobs and late blobs.
- Retention expiry at the seam.
- Throttling and disconnects.
- Storage errors.
- Archive-tier blobs.
- Schema mismatch.
- Source flapping: repeated switches between Capture blobs and AMQP.

## Fakes

An in-memory blob store and an in-memory AMQP source behind the transport interfaces, so most
tests run without Azure. Azurite covers blob storage locally.

## Models

The seam protocol and the ownership and fencing protocol are small enough to model, for example
in TLA+ (a formal specification language), before coding. See
[The per-partition reader](reader.md#states) and
[Coordination and checkpoints](coordination.md#coordinator).

## Benchmarks

A harness that reports MB/s and events/s per source and for the merge. See
[Performance](performance.md).
