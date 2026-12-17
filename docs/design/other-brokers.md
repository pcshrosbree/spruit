# Other brokers

> **TL;DR:** Other brokers are out of scope for now, but the design leaves room for them. Kafka is the most likely second connector. A group may mix brokers, each behind its own connector, and each connector must supply a merge time that never decreases, a common event envelope, tagged positions and watermarks.

> **Status:** design; not implemented yet. Other brokers are out of scope for now. This page
> records what the design must leave room for.

Spruit's surface generalises to other brokers. Reading old events straight from storage,
bypassing the broker, mostly does not: most other brokers tier storage on the server side, so
the broker fetches old events for the consumer.

## The landscape

These facts were taken from search listings on 16 December 2026 and have not been checked
against their sources. Check them before relying on them.

| Broker | Situation | Fit |
| --- | --- | --- |
| Kafka family (Confluent, MSK, Redpanda, Event Hubs' Kafka endpoint) | Tiered storage production-ready since Kafka 3.9 ([KIP-405](https://cwiki.apache.org/confluence/display/KAFKA/KIP-405%3A+Kafka+Tiered+Storage)). Transparent, but the broker fetches old data on the consumer's behalf. Direct consumer reads of tiered segments are open proposals ([KIP-1248](https://cwiki.apache.org/confluence/spaces/KAFKA/pages/399279145/KIP-1248+Broker+support+for+remote+tiered+storage+fetch+from+consumer), KIP-1254). | Best second connector |
| Amazon Kinesis | Retention up to 365 days, so no archive to switch to ([retention](https://docs.aws.amazon.com/streams/latest/dev/kinesis-extended-retention)). Reads limited to 2 MB/s per shard. Shards split and merge. | Possible; needs its own archiver |
| Apache Pulsar | Tiered storage transparent to clients, broker-mediated ([tiered storage](https://pulsar.apache.org/docs/concepts-tiered-storage/)). | Same opportunity as Kafka |
| Google Pub/Sub | Retention up to 31 days, ordering opt-in, no partition-and-offset log ([retention](https://docs.cloud.google.com/pubsub/docs/subscription-message-retention)). | Poor |
| Redpanda Iceberg topics | Parquet files in the tiered-storage bucket ([Iceberg topics](https://docs.redpanda.com/current/manage/iceberg/about-iceberg-topics)). | A clean format for cold (archived) data |

## What carries over

- A partition as an ordered log with a monotonic position.
- A live source plus an optional cold source.
- Seam checking by overlap: proving continuity where the cold source and the live source meet
  ([invariant 4](invariants.md)).
- [Partition groups](groups-and-merge.md#partition-groups), watermarks
  ([invariant 10](invariants.md)) and vector checkpoints, one position per partition.

## What does not

- The position type: an integer in Event Hubs, a long string in Kinesis, a compound id in
  Pulsar. The core must treat it as opaque but ordered.
- Partition topology changes, such as Kinesis shards splitting and merging.
- The cold format. Each connector that has a cold path needs its own cold reader.

Where a broker's archive is already transparent, because the broker fetches old events itself,
there is no cold path. Spruit's value there is grouping, deterministic merge and coordination.

## Mixed-broker groups

A partition group may hold partitions from different brokers, for example Event Hubs and Kafka
side by side. This is a design goal, and it needs no new layer. Each broker sits behind its own
connector. Every connector presents the same partition-source surface, so the core merges them
exactly as it merges any group.

There is no multiplexing source that hides several brokers behind one connector. That would
duplicate the merge and make each backend harder to test alone
([decision 0013](../decisions/0013-mixed-broker-groups-through-connectors.md)).

The connector interface must not rule mixed groups out. Each connector has to supply:

- **A monotone merge time.** Event Hubs stamps enqueued time at the broker. A Kafka record
  timestamp can be set by the producer and can go backwards within a partition. Every
  connector exposes a time that never decreases within a partition: broker append time where
  available, otherwise a running maximum of the timestamps seen in that partition.
- **A common envelope.** Kafka keys and headers are raw bytes; Event Hubs properties are typed.
  The shared event type is the lowest common denominator, with broker-specific extras carried
  separately. Payload schema stays the consumer's concern.
- **Tagged positions.** A group checkpoint is a vector of positions of different kinds, each
  tagged with its connector.
- **Watermarks with the same meaning.** The promise in [invariant 10](invariants.md) holds
  whatever the broker.

Each group also needs an explicit stall policy, because one backend can be unavailable while
the others run. See [Stall policy](groups-and-merge.md#stall-policy).

## Chained sources

The same surface would also allow chaining: reading a stream's history from one backend and
continuing in another, as in a migration from Event Hubs to Kafka. The point where one backend
hands over to the next is a seam, like the one between cold and live, one level up. Chaining is
not planned and is not built, but nothing in the design may preclude it
([decision 0014](../decisions/0014-chained-sources-not-precluded.md)).
