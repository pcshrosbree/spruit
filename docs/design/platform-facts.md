# Platform facts

> **TL;DR:** This page lists the Event Hubs and Capture facts the design relies on, each with its Microsoft Learn source, as checked on 16 and 17 December 2026. It also gives the Avro record schema that Capture writes, and lists the assumptions that early experiments against the real service (spikes) must confirm.

> **Status:** checked against Microsoft Learn on 16 and 17 December 2026. Re-check a fact before a
> design or code change depends on it; the service changes.

Only the verified facts and the Avro record schema below come from Microsoft Learn. Treat every
other statement about platform behaviour as an assumption until a spike or a test confirms it.
This includes the behaviour observed in production.

## Verified facts

| Topic | Fact | Source |
| --- | --- | --- |
| Feature name | Event Hubs Capture. "Archive" is the old name and still appears in API property names such as `skipEmptyArchives`. | [Capture overview][capture], [Resource Manager reference][arm] |
| Tiers | Standard, Premium and Dedicated. Not Basic. | [Capture overview][capture], [Enable Capture][enable] |
| File format | Apache Avro object container files. Encoding is `Avro` or `AvroDeflate`; `AvroDeflate` is flagged for deprecation in newer API versions. | [Capture overview][capture], [Exploring captured Avro files][avro], [Resource Manager reference][arm] |
| Parquet | Only through a separate Stream Analytics no-code job writing to Data Lake Storage Gen2. Not part of native Capture. | [Parquet capture][parquet], [Capture overview][capture] |
| Capture window | Time 60 to 900 seconds (default 300). Size 10,485,760 to 524,288,000 bytes (default 300 MB). The window closes when it reaches the configured time or size limit. | [Capture overview][capture], [Enable Capture][enable], [Resource Manager reference][arm] |
| Blob path | `{Namespace}/{EventHub}/{PartitionId}/{Year}/{Month}/{Day}/{Hour}/{Minute}/{Second}`, with the date and time fields zero-padded. The documented example has an `.avro` extension. The name format is configurable. | [Capture overview][capture], [Enable Capture][enable] |
| Blob timing | Each partition captures independently and writes one completed block blob per window. The name reflects when the window closed. | [Capture overview][capture] |
| Empty windows | By default an empty file is written when a window has no events. `skipEmptyArchives` turns that off. | [Capture overview][capture], [Enable Capture][enable], [Resource Manager reference][arm] |
| History start | Capture only holds events that arrived after it was enabled. | [Capture overview][capture] |
| Storage outage | When storage is reachable again, Capture backfills only the events the hub still retains. | [Capture overview][capture] |
| Destination | Blob Storage or Data Lake Storage Gen2, in a non-premium account, which may be in a different region from the hub. | [Capture overview][capture] |
| Hub retention | Default 1 hour. Maximum 7 days on Standard, 90 days on Premium and Dedicated. Compacted hubs instead eventually keep only the latest event per key. | [Features and terminology][features], [Quotas and limits][quotas] |
| Readers | Consumer groups per hub: 1 on Basic, 20 on Standard, 100 on Premium, 1,000 on Dedicated. In each consumer group, a partition has one exclusive (epoch) reader, or up to 5 non-epoch readers; an epoch reader disconnects the non-epoch ones. | [Quotas and limits][quotas], [Event Hubs FAQ][faq] |
| Egress | 2 MB/s or 4,096 events/s per throughput unit on Basic and Standard, shared by every reader of the namespace. Premium and Dedicated set no fixed figure per unit. | [Quotas and limits][quotas] |
| Partition count | Can be increased after creation on Premium and Dedicated only. | [Features and terminology][features] |
| Maximum event size | 1 MB on Standard and Premium, 20 MB on Dedicated. | [Quotas and limits][quotas] |
| Geo-replication | Premium and Dedicated. After a forced promotion, offsets for data that had not replicated can differ between regions. The checkpoint format also changes once geo-replication is enabled. | [Geo-replication][geo] |
| Event Processor | Ownership is a record per partition in a checkpoint store, scoped to one namespace, hub and consumer group. Exclusive reading on the wire is enforced with the AMQP receiver epoch. A checkpoint holds an offset and a sequence number. | [Partition load balancing][balance] |
| Emulator | The Event Hubs emulator does not support Capture. | [Emulator overview][emulator] |

## Avro record schema

Each record in a Capture file has this schema ([Exploring captured Avro files][avro]):

```json
{
  "type": "record",
  "name": "EventData",
  "namespace": "Microsoft.ServiceBus.Messaging",
  "fields": [
    {"name": "SequenceNumber", "type": "long"},
    {"name": "Offset", "type": "string"},
    {"name": "EnqueuedTimeUtc", "type": "string"},
    {"name": "SystemProperties", "type": {"type": "map", "values": ["long", "double", "string", "bytes"]}},
    {"name": "Properties", "type": {"type": "map", "values": ["long", "double", "string", "bytes"]}},
    {"name": "Body", "type": ["null", "bytes"]}
  ]
}
```

Spruit's planned Avro decoder is specialised to this schema and falls back to a generic decoder
if a file's writer schema differs
([decision 0012](../decisions/0012-hand-written-avro-decoder.md)).

## Observed behaviour, not in the documentation

**Sequence numbers within a partition always increase, but not always by one.** Very
occasionally one or two numbers are skipped. Such skips have been seen in production use of
Event Hubs. The documentation does not mention them, so the spikes are to confirm them. The
design tolerates skips everywhere, whatever the spikes find ([invariant 3](invariants.md)).

**AMQP receivers can stall.** In production use some years ago, receivers stopped getting
events for 10 to 15 minutes, every few weeks, while the partition went on receiving them. Whether this still happens, and whether Capture keeps
writing during such a stall, is not known. A stall cannot be produced on demand, so no spike
can settle it; the reader is designed to detect one
([Switching policy](reader.md#switching-policy)).

## Assumptions and open questions

The design also rests on statements that no source above confirms. Each is to be checked in
the spikes, and the open questions about the platform will be tracked as issues.

- Reading a range of events from Capture blobs is much faster than reading the same events
  from the hub. Spike B in the [roadmap](../../ROADMAP.md) measures this
  ([Performance](performance.md)).
- A ranged GET of roughly the first 64 KB of a blob reads its first record in the common case.
  An event can be larger than that, so 64 KB is a first estimate, and the reader reads further,
  in bounded steps, when the first record does not fit.
- Open question: the exact string formats of `EnqueuedTimeUtc` and `Offset` in Capture files.

## Sources

### Microsoft Learn

Microsoft Learn pages were read on 16 December 2026, except the emulator overview, read on
17 December 2026.

- [Event Hubs Capture overview][capture]
- [Exploring captured Avro files][avro]
- [Enable Capture through the portal][enable]
- [Event Hubs quotas and limits][quotas]
- [Event Hubs features and terminology][features]
- [Geo-replication in Event Hubs][geo]
- [Partition load balancing for event processing][balance]
- [Capture data from Event Hubs in Parquet format][parquet]
- [Resource Manager reference for `Microsoft.EventHub/namespaces/eventhubs`][arm]
- [Azure Event Hubs emulator overview][emulator]

### Third-party sources

Third-party sources, for the Rust libraries and for other brokers, were taken from search
listings on 16 December 2026. Check each against its page before relying on it:

- [fe2o3-amqp](https://docs.rs/fe2o3-amqp/),
  [azure_messaging_eventhubs](https://docs.rs/azure_messaging_eventhubs) and
  [azeventhubs](https://docs.rs/crate/azeventhubs/latest): see [Rust](rust.md).
- [KIP-405: Kafka Tiered Storage](https://cwiki.apache.org/confluence/display/KAFKA/KIP-405%3A+Kafka+Tiered+Storage),
  [KIP-1248: broker support for remote tiered storage fetch from consumer](https://cwiki.apache.org/confluence/spaces/KAFKA/pages/399279145/KIP-1248+Broker+support+for+remote+tiered+storage+fetch+from+consumer),
  [Kinesis data retention period](https://docs.aws.amazon.com/streams/latest/dev/kinesis-extended-retention),
  [Pub/Sub subscription message retention](https://docs.cloud.google.com/pubsub/docs/subscription-message-retention),
  [Pulsar tiered storage](https://pulsar.apache.org/docs/concepts-tiered-storage/) and
  [Redpanda Iceberg topics](https://docs.redpanda.com/current/manage/iceberg/about-iceberg-topics):
  see [Other brokers](other-brokers.md).

[capture]: https://learn.microsoft.com/azure/event-hubs/event-hubs-capture-overview
[avro]: https://learn.microsoft.com/azure/event-hubs/explore-captured-avro-files
[enable]: https://learn.microsoft.com/azure/event-hubs/event-hubs-capture-enable-through-portal
[quotas]: https://learn.microsoft.com/azure/event-hubs/event-hubs-quotas
[features]: https://learn.microsoft.com/azure/event-hubs/event-hubs-features
[faq]: https://learn.microsoft.com/azure/event-hubs/event-hubs-faq
[geo]: https://learn.microsoft.com/azure/event-hubs/geo-replication
[balance]: https://learn.microsoft.com/azure/event-hubs/event-processor-balance-partition-load
[parquet]: https://learn.microsoft.com/azure/stream-analytics/capture-event-hub-data-parquet
[arm]: https://learn.microsoft.com/azure/templates/microsoft.eventhub/namespaces/eventhubs
[emulator]: https://learn.microsoft.com/azure/event-hubs/overview-emulator
