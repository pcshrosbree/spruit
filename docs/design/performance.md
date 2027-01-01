# Performance

> **Status:** design. Of the techniques below, only the parser is built. A file is also [read from storage in parts](#a-file-from-storage-in-parts), one after the other. An early experiment, spike B, has measured the speed of a simple blob reader. What the decoder allocates [has been counted](../../spikes/results/allocations.md). The speed of no technique below has been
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

## A file from storage, in parts

Spruit reads a Capture file from Azure Storage with one request for each part. **A part has 4 MiB at most, for every file.** The last one of a file can be shorter. Both languages do it this way. Neither offers a public call for it in an ordinary build yet. They ask for one part at a time.

**Why 4 MiB:**

- **No event comes out before its whole block is there.** The largest block that we have seen had [2,700,306 bytes](../../spikes/results/block-size-run.md#the-largest-blocks). A part of 4 MiB has room for the header and a first block of that size, so one request is mostly enough for the first events.
- **A smaller part means more requests.** Each one is paid for and takes a round trip. A file of 105 MB takes 26 requests with 4 MiB, and 101 with 1 MiB, if none has to be made again.
- **A larger part takes more memory,** and the first event has to wait for all of it.

The maintainer chose this size. No program can set it.

**What the stored bytes of a file take in memory while it is read.** Spruit keeps them in one buffer. All of this is calculated for .NET, not measured. What Rust does differently is below the list:

| When | What the buffer needs room for |
| --- | --- |
| A block begins in the part that is being fetched | What lies between the block's start and the end of that part: 4 MiB at most |
| A block began in an earlier part, and the next one completes it | The bytes of it that have come, and the next part |
| A block began in an earlier part, and the next part cannot complete it | The whole block, and less than one part more, as soon as Spruit knows the block's length. The parts come one after the other |

Besides, each request reads into two pieces of its own, of 64 KiB each at most. They are not in the numbers below.

So a partition in the middle of a busy file takes about 4 to 6 MiB for its stored bytes, if the header is small and all blocks up to and including the present one have about 2 MB. That is 128 to 192 MiB for 32 partitions, and 4 to 6 GiB for 1,024. The events of the block that is being read come on top, with the memory for decompressing it if the file is compressed, and so does what the program keeps. A budget for the memory of all partitions together is still to be decided ([#31](https://github.com/pcshrosbree/spruit/issues/31)).

- **The buffer never gets smaller within a file.** After a large header or a large block, it keeps that size, and it grows again if a later block needs more. While Spruit reads the header, it at least doubles each time that it grows, or grows to the length of the file if that is less. The old buffer and the new one are there together for a moment.
- **A small `block-bytes` makes the requests small too.** Spruit never reads further ahead than [that limit](../../spec/capture-file.md#limits) for one stored block. If a program sets it well below 4 MiB, a file takes more requests.

**In Rust,** the buffer grows only by the bytes that have come, for the header and for a block. So it never asks for more room than the header or the largest block takes as far as it has come, and one part, whatever length the file claims for a block. A part comes into memory of its own first, and is then copied behind the bytes that are there. So while it is copied, up to 4 MiB more are in use. While the buffer grows, the old one can be there beside the new one, as in .NET.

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
- **Listing.** List blobs by date prefix and cache the listings. Never list a whole container. The list of a partition's files has a bound of 10 million files
  ([decision 0111](../decisions/0111-when-storage-gives-wrong-answers-or-lists-without-an-end.md)). In .NET, a list of
  10 million files with ordinary names took 500 MB, and 755 MB at its highest moment. The largest list that we
  tried within the bounds took 1,092 MB, and 1,551 MB at its highest moment. We measured that on one computer
  ([decision 0130](../decisions/0130-more-exact-rules-for-reading-files-from-storage.md)). In Rust, a program with a
  list of 10 million made-up files with ordinary names took 1,050 MB at its highest moment. A read that goes on lists
  the files again and compares the two lists. With two such lists, the program took 2,090 MB. We measured that on one
  computer too, without the requests to storage. We haven't measured the longest names and ETags for Rust.
- **Index search.** To read a blob's first record, a ranged GET of roughly the first 64 KB of
  the blob should be enough. This size is an estimate to confirm against real files. See
  [Seeking](reader.md#seeking).
- **Placement.** Run the reader in the same Azure region as the storage account.
- **AMQP.** Use a large link credit and batched delivery, with one connection per namespace.
- **Merge.** Read ahead on every partition up to the same point in time, under one memory budget
  shared by the whole group. See [Partition groups and merge](groups-and-merge.md#merge).
