# Overview

> **Status:** design; not implemented yet.

Spruit is a client library, in .NET and in Rust, that presents each Azure Event Hubs partition
as one continuous stream of events reaching back as far as its Capture archive goes. Old events
are read from Capture blobs in Azure Storage, recent ones from the hub over AMQP, and the switch
between the two is invisible to the consumer.

## Why it is worth building

- Reading blobs is much faster than reading from the hub, and blob reads do not use the hub's
  egress allowance. The first spike measures the difference; see
  [Performance](performance.md).
- Capture keeps events long after the hub's retention period, at most 7 days on Standard and
  90 days on Premium and Dedicated, has expired. See [Platform facts](platform-facts.md).
- With existing clients, a consumer that needs both sources must read them separately and
  stitch the two streams together by hand.

## In scope

- A per-partition hybrid reader that moves from blob to AMQP and back, any number of times.
  See [The per-partition reader](reader.md).
- A choice of starting position: earliest, latest, a sequence number or a time. A separate
  query says how far back the available history goes.
- Partition groups: sets of partitions, across hubs, namespaces and subscriptions, merged into
  one deterministic stream. See [Partition groups and merge](groups-and-merge.md).
- A coordinator that assigns groups to service instances and stores checkpoints, replacing the
  Event Processor. See [Coordination and checkpoints](coordination.md).
- .NET adapters: an F# package, Reactive Extensions, and the
  [Trill fork](https://github.com/pcshrosbree/Trill).
- A Rust adapter that produces Arrow record batches for Ferrill, a separate project: a columnar
  Rust stream-processing engine built on Arrow. See [Architecture](architecture.md).

## Out of scope for now

- Sending events.
- Other brokers. The design leaves room for them; see [Other brokers](other-brokers.md).
- The Parquet capture path, which is a separate Stream Analytics job.

## Background

The design draws on two kinds of earlier experience:

- Reading Event Hubs directly over AMQP, with AMQP Lite in C#, rather than through the Azure
  SDK. This shapes the live reader and the transport choice
  ([decision 0010](../decisions/0010-amqp-transport.md)).
- Running systems that spread load over many event hubs across several Azure subscriptions.
  They treated all the partitions as one flat set and merged events across them. This shapes
  partition groups, the deterministic merge, and a coordinator that works across the whole
  configured set rather than per hub.
