# Performance

> **Status:** design; not implemented yet. None of the techniques below has been measured yet.

Measure before optimising. Spruit's main promise is that reading Capture blobs is much faster
than reading from the hub, so the first spike compares throughput from Capture blobs with
throughput over AMQP, on real hubs in the Standard and Premium tiers. Its result decides
whether the rest of the library is worth building.

## Measuring

A benchmark harness reports MB/s and events/s per source and for the merge. See
[Testing strategy](testing-strategy.md#benchmarks).

## Techniques

- **Fetching.** Parallel ranged GETs within a blob, prefetch of the next blob while decoding the
  current one, and a bounded channel in front of the consumer ([invariant 13](invariants.md)).
- **Decoding.** Avro container blocks are independently decodable between sync markers. Decode
  blocks in parallel, then return the records in their original order.
- **Parser.** A decoder specialised to Capture's fixed schema avoids allocating a generic Avro
  object for each record. Body bytes are zero-copy slices
  ([decision 0012](../decisions/0012-hand-written-avro-decoder.md)).
- **Listing.** List by date prefix and cache results. Never list a whole container.
- **Index search.** A ranged GET of roughly the first 64 KB of a blob should be enough to read
  its first record. This size is an estimate to confirm against real files. See
  [Seeking](reader.md#seeking).
- **Placement.** Run the reader in the same Azure region as the storage account.
- **AMQP.** Large link credit, batched delivery, one connection per namespace.
- **Merge.** Read ahead on every partition up to the same point in time, under one memory budget
  shared by the whole group. See [Partition groups and merge](groups-and-merge.md#merge).
