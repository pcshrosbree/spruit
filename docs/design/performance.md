# Performance

> **Status:** design; not implemented yet. None of the techniques below has been measured yet.

Measure before optimising. Spruit rests on the expectation that reading Capture blobs is much faster
than reading from the hub. Spike B in the [roadmap](../../ROADMAP.md), an early experiment, therefore compares throughput
from Capture blobs with throughput over AMQP, on real hubs in the Standard and Premium tiers. Its result
decides whether the rest of the library is worth building; the roadmap gives the pass mark,
fixed before measuring.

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
- **Parser.** A decoder specialised to Capture's fixed schema avoids allocating a generic Avro
  object for each record. Each event body is a zero-copy slice of the buffer the record was read
  into ([decision 0012](../decisions/0012-hand-written-avro-decoder.md)).
- **Listing.** List blobs by date prefix and cache the listings. Never list a whole container.
- **Index search.** To read a blob's first record, a ranged GET of roughly the first 64 KB of
  the blob should be enough. This size is an estimate to confirm against real files. See
  [Seeking](reader.md#seeking).
- **Placement.** Run the reader in the same Azure region as the storage account.
- **AMQP.** Use a large link credit and batched delivery, with one connection per namespace.
- **Merge.** Read ahead on every partition up to the same point in time, under one memory budget
  shared by the whole group. See [Partition groups and merge](groups-and-merge.md#merge).
