# Overview

> *Spruit is a .NET and Rust client library, in early development, that is to read each Event Hubs partition as one continuous stream: old events from Capture blobs, recent ones over AMQP. Partitions from different hubs, namespaces and subscriptions will be able to form a partition group, and Spruit is to merge each group into one stream, in a deterministic order unless the group carries on through a stall. Its coordinator, which is to assign groups to service instances and store checkpoints, will replace the Event Processor.*

> **Status:** design, built in part. The [roadmap](../../ROADMAP.md#where-to-start) says what exists.

Spruit is a client library, in .NET and in Rust, that presents each Azure Event Hubs partition
as one continuous stream of events. If the program names a Capture location, the stream reaches back as far as the files there go: old events
are read from Capture blobs in Azure Storage, recent ones from the hub over AMQP, and the switch
between the two is automatic. Every switch yields a mode-change item, which the consumer may
watch for or ignore.

For a partition, the .NET and Rust readers are to give the same events and gaps from the same
inputs: one specification and one set of test data serve both. Their calls follow each language's habits, so
one can have a call that the other does without. Each language also has adapters of its own.

## Why it is worth building

- Capture keeps events long after the hub's retention period has expired. The hub keeps events
  for at most 7 days on Standard and 90 days on Premium and Dedicated. See
  [Platform facts](platform-facts.md).
- Blob reads are not bound by the hub's limits on readers: a fixed number of consumer groups,
  and a few readers per partition in each. Nor do they use the hub's egress allowance. A consumer
  that can accept running about one Capture window behind the hub can read from the blobs alone while
  Capture keeps writing, however many other readers there are.
  See [Switching policy](reader.md#switching-policy).
- With existing clients, a consumer that needs both sources must read them separately and
  stitch the two streams together by hand.

Spruit does not depend on being faster ([decision 0034](../decisions/0034-spike-b-does-not-decide-whether-to-build.md)).
[Performance](performance.md) gives what was measured, and what is still to be tried.

[Why Spruit](why-spruit.md) compares Spruit with Microsoft's client library, and says what Spruit does
not do.

## In scope

- A per-partition hybrid reader that moves between Capture blobs and AMQP in either direction,
  any number of times. See [The per-partition reader](reader.md).
- Hubs without Capture, if the program says that the hub has no Capture: read live only, and as far back as the hub keeps its events
  ([decision 0063](../decisions/0063-a-hub-without-capture.md)).
- A choice of starting position: earliest, newest, a time, a sequence number or an offset. A separate
  query says how far back the available history goes.
- Partition groups: sets of partitions that may span hubs, namespaces and subscriptions. Each
  group is merged into one stream, in a deterministic order unless it carries on through a
  stall. See
  [Partition groups and merge](groups-and-merge.md).
- A coordinator that assigns groups to service instances and stores checkpoints, replacing the
  Event Processor. See [Coordination and checkpoints](coordination.md).
- .NET adapters: an F# package, Reactive Extensions, and the
  [Trill fork](https://github.com/pcshrosbree/Trill).
- A Rust adapter that produces Arrow record batches for a columnar Rust stream-processing
  engine built on Arrow. See [Architecture](architecture.md).
- Sending events with an identifier and a counter in each, and using both when reading, to find
  missing and repeated events ([decision 0125](../decisions/0125-spruit-can-send-events-and-number-them.md)). The first release requires a .NET writer. When a Rust writer will ship is open.
  See [stage 6 of the roadmap](../../ROADMAP.md#6-an-identifier-and-a-counter-in-each-event).

## Out of scope for now

- Other brokers. The design leaves room for them; see [Other brokers](other-brokers.md).
- Reading the Parquet files that a separate Stream Analytics job writes (the Parquet capture
  path), which is not part of Capture itself.
- Notices from Azure Event Grid that Capture has [written a file](platform-facts.md#verified-facts). One day they could
  be an optional hint that saves requests for the list of files. They could not take the list's
  place, since a notice can come twice, out of order or not at all.

## Background

The design draws on two kinds of earlier experience:

- Reading Event Hubs directly over AMQP, with AMQP Lite in C#, rather than through the Azure
  SDK. This shapes the live reader, which is now to use another library
  ([decision 0018](../decisions/0018-dotnet-amqp-transport-microsoft-azure-amqp.md)).
- Running systems that spread load over many event hubs across several Azure subscriptions.
  They treated all the partitions as one flat set and merged events across them. This shapes
  partition groups, the deterministic merge and the coordinator. The coordinator assigns groups to
  service instances across the whole configured set, not per hub.
