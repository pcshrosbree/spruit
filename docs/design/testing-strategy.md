# Testing strategy

> **Status:** design, built in part: both libraries share cases for Capture files, for the files of a partition, for file names, for retries and for storage's answers. Some retry cases are for one language only. Both also read AMQP messages, made-up ones and 59 recorded ones. This page explains what the design needs tested,
> and why. How to write and run tests (layout, commands, golden-data rules, coverage) is in the
> contributor guide, [Testing](../contributing/testing.md). How the author of a program tests it is in [Testing a program that uses Spruit](testing-programs.md).

Spruit has two implementations of one specification, in .NET and in Rust. Their outputs for the
same input must agree as the specification requires, or the second implementation is not worth
having. The reader switches
between Capture blobs and the live hub over AMQP, and the point where it switches is the *seam*.
Wherever continuity can be proven, the events must flow across the seam as if from one source:
none lost, none repeated, the common view the same ([invariant 8](invariants.md)). The consumer may still observe the switch through
its mode-change item ([invariant 9](invariants.md)), and any gap the reader reports
([invariant 7](invariants.md)). The strategy follows from these two needs.

## Golden data

Capture files with their expected results are in [`testdata/`](../../testdata/README.md), and the
tests of both implementations read them. Most are made up. The real ones are two small files, and [59 recorded events](../../testdata/pairs/README.md), each as the AMQP message and in one of Capture's files.
Three of these files follow each other directly. None of the events was sent through Kafka's endpoint or over HTTPS.

## Differential fidelity

Read the same range of events from Capture blobs and over AMQP. The common view of every event must
match, for the values that decisions
[0019](../decisions/0019-event-fidelity-across-capture-and-the-hub.md) and [0045](../decisions/0045-the-event-model.md) cover. The origin flag is
checked apart, and an unsigned 64-bit property above the signed maximum has a documented result for each
origin. This is the acceptance test for the reader ([invariant 8](invariants.md),
[Fidelity](reader.md#fidelity)).

## Cross-implementation

Run the .NET and Rust implementations on the same golden inputs. They must give identical item
streams: the same items in the same order, except where the specification states a freedom,
such as the order across sources of some mode changes and gap items in a merged stream
([the merge rules](../../spec/merge.md#golden-merge-cases)).

A Capture file that somebody replaces in the middle of a read is no golden input: the two readers can have got a
different part of it. Tests with a storage server check each result against the bytes that arrived and the failure that followed
([ITEM-22](../../spec/stream-items.md#what-is-not-an-item)).

## Deterministic merge

Property tests merge the same events many times. Each run varies when events arrive, and
whether each partition is read from Capture blobs or over AMQP. Under the Wait stall policy,
the order of the merged events must be identical in every run ([invariant 11](invariants.md)), and
their common views the same, as [invariant 8](invariants.md) defines that. Each event's origin flag follows the
origin it was read from, and only a live event can have a native view; both are checked apart. That holds as long as no partition's stream fails. Normal ends are part of these runs, also of a partition without events, and of one
whose events are still held. Runs that end with a source's
error can stop at different events of that order, so their endings are checked against
[MERGE-17](../../spec/merge.md#items-of-the-merged-stream). Mode-change items depend on when each source switches, so
they are checked separately. Runs that carry on through a stall are checked for their gap items, for
keys (release time, source id, sequence number) that only increase within the run, and, as long as no
partition's stream fails, for each partition's events, all there and in order ([Stall policy](groups-and-merge.md#stall-policy)).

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

All tests run without Azure today. Both libraries have an in-memory hub for their tests, behind an internal interface to the hub. An in-memory
blob store is planned. The storage tests of both libraries use a small local server of their own. Azurite, the local
Azure Storage emulator, is not used so far.

## Models

The seam protocol and the ownership and fencing protocol are small enough to model, for example
in TLA+, before coding. See
[The per-partition reader](reader.md#states) and
[Coordination and checkpoints](coordination.md#coordinator).

## Benchmarks

A benchmark harness, still to be written, will report MB/s and events/s for Capture blob reads, for AMQP reads and for
the merge. See
[Performance](performance.md).
