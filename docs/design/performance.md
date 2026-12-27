# Performance

> **Status:** design. Of the techniques below, only the parser is built. An early experiment, spike B, has measured the speed of a simple blob reader. What the decoder allocates [has been counted](../../spikes/results/allocations.md). The speed of no technique below has been
> measured on its own.

Measure before optimising. A statement about Spruit's speed cites a measurement.

## What has been measured

Spike B in the [roadmap](../../ROADMAP.md) read the same events from one partition in two ways: from Capture blobs, and over AMQP with a tuned
receiver from the official Event Hubs SDK. Decoding is included in both.

| Tier | Receiver, median events/s | Capture blobs, median events/s | Ratio of the medians |
| --- | --- | --- | --- |
| Premium | 20,954 | 39,716 | 1.895 |
| Standard | 1,140 | 28,487 | 24.996 |

Standard is for comparison only: why its ratio is so much larger was not investigated. On Premium, the receiver's fastest setting used the largest batch
that was tried, so a larger batch might make the receiver faster, and the ratio lower.

Neither ratio is a promise for other hubs. The receiver's short tuning trials varied widely on both tiers, for a reason that was not investigated:
one on Premium, at 42,969 events a second, was faster than any run from Capture blobs, and one on Standard ran at 19,646, against 663 to 1,414 for the
other 23 ([Tuning the receiver](../../spikes/results/spike-b.md#tuning-the-receiver)).

[Spike B's results](../../spikes/results/spike-b.md) give the runs, the load and the machine. Whether Spruit is built does not depend on this ratio
([decision 0034](../decisions/0034-spike-b-does-not-decide-whether-to-build.md)).

The spike's blob reader was a simple one. It downloaded each blob whole, and while it decoded one blob it downloaded the next. It did not try parallel ranged reads within a blob, decoding blocks in parallel, or fetching more than one blob ahead, and it read one partition. How much
each of these would change the ratio is not known.

A further test, made after the result was known, downloaded the same 25 Premium blobs without decoding them. It took 45.1 to 47.3 seconds over one
connection, and 7.0 to 7.3 seconds over eight. The blob reader's measured runs had taken 46.7 to 48.8 seconds, only a little longer than the download alone
over one connection, so the download probably limited the reader. This does not show how fast a reader with eight connections would be: how much time decoding
takes was not measured.

## Measuring

A planned benchmark harness will report MB/s and events/s separately for Capture blob reads and
AMQP reads. It will also report both rates for the merged output of a
[partition group](groups-and-merge.md#partition-groups). See
[Testing strategy](testing-strategy.md#benchmarks).

## Planned techniques

- **Fetching.** Use parallel ranged GETs within a blob, and prefetch the next blob while
  decoding the current one. Pass records to the consumer through a bounded channel
  ([invariant 13](invariants.md)).
- **Decoding.** Each Avro container block between sync markers can be decoded independently. Decode
  blocks in parallel, then return the records in their original order.
- **Parser.** A decoder specialised to the Capture schemas that Spruit recognises avoids allocating a generic Avro
  object for each record. The decoder gives each event body as a zero-copy slice of the buffer the
  record was read into ([decision 0012](../decisions/0012-hand-written-avro-decoder.md)). The
  .NET default normally copies it into the event's own memory; pooled batches can keep the slice
  ([decision 0036](../decisions/0036-who-owns-an-events-memory.md)).
- **Listing.** List blobs by date prefix and cache the listings. Never list a whole container. The list of a partition's files has a bound of 10 million files, kept as numbers. By calculation, not measured, that is about 400 MB with ordinary names, and up to about 200 MB more if very long numbers stand at their end
  ([decision 0111](../decisions/0111-when-storage-gives-wrong-answers-or-lists-without-an-end.md)).
- **Index search.** To read a blob's first record, a ranged GET of roughly the first 64 KB of
  the blob should be enough. This size is an estimate to confirm against real files. See
  [Seeking](reader.md#seeking).
- **Placement.** Run the reader in the same Azure region as the storage account.
- **AMQP.** Use a large link credit and batched delivery, with one connection per namespace.
- **Merge.** Read ahead on every partition up to the same point in time, under one memory budget
  shared by the whole group. See [Partition groups and merge](groups-and-merge.md#merge).
