# Testing strategy

> **Status:** design; not implemented yet. This page explains what the design needs tested,
> and why. How to write and run tests (layout, commands, golden-data rules, coverage) is in the
> contributor guide, [Testing](../contributing/testing.md).

Spruit has two implementations of one specification, in .NET and in Rust. Their outputs for the
same input must agree as the specification requires, or the second implementation is not worth
having. The reader switches
between Capture blobs and the live hub over AMQP, and the point where it switches is the *seam*.
Wherever continuity can be proven, the events must flow across the seam as if from one source:
none lost, none repeated, every field the same. The consumer may still observe the switch through
its mode-change item ([invariant 9](invariants.md)), and any gap the reader reports
([invariant 7](invariants.md)). The strategy follows from these two needs.

## Golden data

The golden data will be a set of small real Capture blobs and recorded AMQP messages covering
the same range of events. They will be checked in with their expected outputs under
[`testdata/`](../../testdata/README.md) once the spikes have produced them.

## Differential fidelity

Read the same range of events from Capture blobs and over AMQP. Every field of every event must
match. This is the acceptance test for the reader ([invariant 8](invariants.md),
[Fidelity](reader.md#fidelity)).

## Cross-implementation

Run the .NET and Rust implementations on the same golden inputs. They must give identical item
streams: the same items in the same order, except where the specification states a freedom,
such as the order across sources of some mode changes and gap items in a merged stream
([the merge rules](../../spec/merge.md#golden-merge-cases)).

## Deterministic merge

Property tests merge the same events many times. Each run varies when events arrive, and
whether each partition is read from Capture blobs or over AMQP. Under the Wait stall policy,
the merged events, and their order, must be identical in every run
([invariant 11](invariants.md)), compared without each event's origin flag, which follows the
origin it was read from. That holds while no partition's stream ends. Runs that end with a source's
error can stop at different events of that order, so their endings are checked against
[MERGE-17](../../spec/merge.md#items-of-the-merged-stream). Mode-change items depend on when each source switches, so
they are checked separately. Runs that carry on through a stall are checked for their gap items, for
keys (release time, source id, sequence number) that only increase within the run, and, as long as no
partition's stream ends, for each partition's events, all there and in order ([Stall policy](groups-and-merge.md#stall-policy)).

## Fault injection

- Sequence holes: skipped sequence numbers ([invariant 3](invariants.md)).
- Missing blobs and late blobs.
- Retention expiry at the seam: the hub no longer holds the events needed to check continuity
  at the switch.
- Throttling and disconnects.
- Storage errors.
- Archive-tier blobs.
- Schema mismatch.
- Source flapping: repeated switches between Capture blobs and AMQP.
- A stalled live link: the AMQP source delivers nothing while Capture keeps writing, and while
  Capture stops too.

## Fakes

Most tests will run without Azure, using an in-memory blob store and an in-memory AMQP source
behind the transport interfaces. Azurite, the local Azure Storage emulator, covers blob storage
locally.

## Models

The seam protocol and the ownership and fencing protocol are small enough to model, for example
in TLA+, before coding. See
[The per-partition reader](reader.md#states) and
[Coordination and checkpoints](coordination.md#coordinator).

## Benchmarks

A benchmark harness, still to be written, will report MB/s and events/s for Capture blob reads, for AMQP reads and for
the merge. See
[Performance](performance.md).
