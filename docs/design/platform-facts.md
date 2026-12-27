# Platform facts

> *This page lists the Event Hubs and Capture facts the design relies on, each with its Microsoft Learn source, as checked on 16 and 17 December 2026, or later where the page says so. It also gives the Avro record schema that Capture writes, and lists the assumptions that early experiments against the real service (spikes) must confirm.*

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
| Blob path | `{Namespace}/{EventHub}/{PartitionId}/{Year}/{Month}/{Day}/{Hour}/{Minute}/{Second}`, with the date and time fields zero-padded. The documented example has an `.avro` extension. The name format is configurable, but a custom format must contain all nine fields, in any order. | [Capture overview][capture], [Enable Capture][enable], [Resource Manager reference][arm] |
| Blob timing | Each partition captures independently and writes one completed block blob per window. The overview says the name reflects when the window closed; on its test set-up, spike A found the name to be the window's start instead ([Observed in the spikes](#observed-in-the-spikes)), so do not rely on the documented statement. | [Capture overview][capture] |
| Empty windows | By default an empty file is written when a window has no events. `skipEmptyArchives` turns that off. | [Capture overview][capture], [Enable Capture][enable], [Resource Manager reference][arm] |
| History start | Capture only holds events that arrived after it was enabled. | [Capture overview][capture] |
| Storage outage | When storage is reachable again, Capture backfills only the events the hub still retains. | [Capture overview][capture] |
| Destination | Blob Storage or Data Lake Storage Gen2, in a non-premium account, which may be in a different region from the hub. | [Capture overview][capture] |
| Hub retention | Default 1 hour. Maximum 7 days on Standard, 90 days on Premium and Dedicated. Compacted hubs instead eventually keep only the latest event per key. | [Features and terminology][features], [Quotas and limits][quotas] |
| Readers | Consumer groups per hub: 1 on Basic, 20 on Standard, 100 on Premium, 1,000 on Dedicated. In each consumer group, a partition has one exclusive (epoch) reader, or up to 5 non-epoch readers; an epoch reader disconnects the non-epoch ones, and while it is connected, new ones are refused. Every hub has the group `$Default`. | [Quotas and limits][quotas], [Event Hubs FAQ][faq], [Features][features], [`OwnerLevel`][ownerlevel] |
| Egress | 2 MB/s or 4,096 events/s per throughput unit on Basic and Standard, shared by every reader of the namespace. Premium and Dedicated set no fixed figure per unit. | [Quotas and limits][quotas] |
| Partition count | Can be increased after creation on Premium and Dedicated only. | [Features and terminology][features] |
| Maximum event size | 1 MB on Standard and Premium, 20 MB on Dedicated. | [Quotas and limits][quotas] |
| Geo-replication | Premium and Dedicated. After a forced promotion, offsets for data that had not replicated can differ between regions. The checkpoint format also changes once geo-replication is enabled. What one run on Premium saw of sequence numbers, offsets and Capture is in [its results](../../spikes/results/geo-replication-run.md). | [Geo-replication][geo] |
| Event Processor | Ownership is a record per partition in a checkpoint store, scoped to one namespace, hub and consumer group. Exclusive reading on the wire is enforced with the AMQP receiver epoch. A checkpoint holds an offset and a sequence number. | [Partition load balancing][balance] |
| How far a partition goes | A `GET` request to the namespace's address gives the numbers of the oldest and the newest event, and the offset and time of the newest. These last two came with version `2015-01`, which the page's example uses. The page that lists it has "(classic)" in its title, and a notice that "Classic" management APIs are retired. The overview puts those at `management.core.windows.net`, and this request goes to `servicebus.windows.net`. The pages do not say whether it will stay. Read on 24 December 2026. | [The request][partition-metadata], [the list][event-hubs-classic], [the overview][event-hubs-rest] |
| Emulator | The Event Hubs emulator does not support Capture. | [Emulator overview][emulator] |
| Notice of a new file | When Capture has created a file, the namespace emits the event `Microsoft.EventHub.CaptureFileCreated` to Azure Event Grid. It has the file's path, type and size, the partition, the number of events, and the first and last sequence number and enqueue time. Event Grid tries to deliver each event at least once to each matching subscription. It does not guarantee the order. It retries for up to 24 hours, and does not retry after some errors. What it cannot deliver it drops, or puts in a storage account if the subscription names one. Read on 24 December 2026. | [Event Hubs as a source][grid-capture], [delivery and retry][grid-delivery] |
| Kafka endpoint | Enabled automatically when a namespace is created; not supported on Basic. Read on 24 December 2026. On that day it was on in a Standard namespace whose template said `kafkaEnabled: false` ([run](../../spikes/results/memory-credit-takeover-run.md#what-was-run)). | [Kafka quickstart][kafka] |

## Avro record schema

Microsoft's documentation gives this schema for each record in a Capture file
([Exploring captured Avro files][avro]); the files spike A checked differ from it in one place,
noted below the schema:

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

Spruit's planned Avro decoder is specialised to these six fields
([decision 0012](../decisions/0012-hand-written-avro-decoder.md)). A file whose writer schema is not one that Spruit
expects stops the read with an error ([decision 0035](../decisions/0035-an-unexpected-capture-schema-stops-the-read.md)),
unless another decoder reads it ([decision 0037](../decisions/0037-which-capture-files-spruit-reads-and-a-replaceable-decoder.md)).

In a sample of 132 files that spike A checked one by one, every file had a writer schema that
differs from this one in one place: the union of `Properties` map values has a fifth member,
`null`, after `bytes`, and a null application property is stored as that `null`
([Observed in the spikes](#observed-in-the-spikes)).

## Observed behaviour, not in the documentation

**Within one history of a partition, sequence numbers always increase, but not always by one.** Very
occasionally one or two numbers are skipped. Such skips have been seen in production use of
Event Hubs. The documentation does not mention them, so the spikes are to confirm them. A
skip alone never ends a read, whatever the spikes find ([invariant 3](invariants.md)). If it lies just
between two Capture files, it gives a gap item, because the reader cannot tell it from a missing file
([decision 0071](../decisions/0071-a-step-between-two-files-is-a-possible-gap.md)).

**AMQP receivers can stall.** In production use some years ago, receivers stopped getting
events for 10 to 15 minutes, every few weeks, while the partition went on receiving them. Whether this still happens, and whether Capture keeps
writing during such a stall, is not known. A stall cannot be produced on demand, so no spike
can settle it; the reader is designed to detect one
with the help of the files ([Switching policy](reader.md#switching-policy)). How it does so on a hub without Capture is open
([decision 0063](../decisions/0063-a-hub-without-capture.md)).

## Observed in the spikes

Seen in December 2026 on one Standard namespace with one throughput unit, Capture windows of
300 seconds, at low load, over a few hours, unless a bullet says otherwise. They are
observations, not documented behaviour or bounds.
[Spike A's results](../../spikes/results/spike-a.md) and
[spike C's results](../../spikes/results/spike-c.md) give the commands, dates and results for their
experiments. Decision 0019 records the later Capture stall experiments.

- **Blob names.** A blob's name is the start of its window, truncated to the whole second, not
  the window's close. Windows do not end exactly on the next blob's name: some events enqueued
  a fraction of a second after it were found in the earlier blob. No bound on that is known
  ([spike A's results](../../spikes/results/spike-a.md#blob-names-and-windows)).
- **Several files with the same second.** On a Premium namespace, with windows of 10,485,760 bytes and a
  high load, up to seven files of a partition had the same second in their names. The first had the
  plain name, and the others `_1`, `_2` and so on before `.avro`. On each of two partitions that
  happened in 89 of the 107 seconds that had a file. Microsoft's pages on Capture and on the name format, as we read
  them on 25 December 2026, don't mention it. If Capture goes on counting that way, a listing's order is no longer the order of the events from an
  eleventh file on ([capture files run](../../spikes/results/capture-files-run.md#several-files-with-the-same-second)).
  In a name format that ends with the partition, the number stood right before `.avro` too, behind the partition's number: `51_0_1.avro` was partition 0's second file
  ([Data Lake run](../../spikes/results/data-lake-run.md#several-files-with-the-same-second-in-another-format)).
- **Files that come late.** In the capture files run, the delay grew during 90 seconds of high load, and files were first
  listed up to 369 seconds after their last event. No file was seen before an earlier one of its partition
  ([capture files run](../../spikes/results/capture-files-run.md#files-that-come-late)).
- **One enqueued time in two files.** In the same run, all 947 windows that were closed by size
  ended between two events with the same enqueued time
  ([capture files run](../../spikes/results/capture-files-run.md#where-a-window-ends)).
- **Time and offset formats.** `EnqueuedTimeUtc` is a string such as `12/17/2026 10:21:14 PM`:
  month first, a 12-hour clock with no leading zero in the hour, and whole seconds. `SystemProperties` also holds
  `x-opt-enqueued-time`, a `long` of milliseconds since the Unix epoch. `Offset` is a string of
  decimal digits.
- **Empty windows.** With `skipEmptyArchives` off, the empty-window files that were opened held
  the header and one block of zero records. All 32 of the capture files run [had 508 bytes](../../spikes/results/capture-files-run.md#files-without-events).
- **Blocks.** On a Standard namespace, with bodies from 100 to 900,000 bytes, the largest block of an uncompressed file
  had 2,700,306 stored bytes, and the most values in one block were 99,954. That is what one run saw, not a bound. A block often ended
  where a sent batch ended, and often didn't ([block size run](../../spikes/results/block-size-run.md#the-largest-blocks)).
- **Wrong questions over HTTPS.** Asked for a partition's range with a partition that is no number, or with a made-up
  `api-version`, a hub answered 500. For a consumer group that doesn't exist it answered 404
  ([block size run](../../spikes/results/block-size-run.md#a-hubs-answers-over-https)).
- **After a new role.** Microsoft says that it can take [up to eight minutes](https://learn.microsoft.com/azure/event-hubs/event-hubs-dotnet-standard-getstarted-send) to take effect. In one run, senders had opened in two rounds in a row, and five of eight were
  still refused after that, the last one 7 minutes and 39 seconds after their identity had been given the role
  ([block size run](../../spikes/results/block-size-run.md#senders-refused-after-a-new-role)).
- **Values Capture changes.** Listed here only where a second client confirmed the type that
  was sent: the .NET Event Hubs SDK sent it, or read the Python-sent value with its exact type.
  Integer types of every width, and booleans, become `long`; `float` becomes `double`;
  timestamps, UUIDs and characters become strings. The unsigned 64-bit value tested, 2^63 + 5,
  was stored wrapped to a negative `long`. A decimal, and a described type (.NET's
  `DateTimeOffset`, `TimeSpan` and `Uri`), is replaced by a string holding an error text, such
  as `System.Decimal cannot be converted to an Avro type`. So is a list, which AMQP does not
  allow as an application property value. The sends succeeded. A replaced value leaves only the
  error text in the record; a changed type or a wrapped value leaves no sign at all. Rows that rest on one client only are on
  [spike A's results](../../spikes/results/spike-a.md).
- **Parts not stored.** The message header, the footer and delivery annotations are not in the
  record.
- **Data Lake Storage Gen2.** Capture wrote files with the usual names and schema there. Asked in the Blob service's form, a listing without a delimiter also has
  folders, with `ResourceType` `directory` and a length of 0. In the names that we tried, `/` sorted before a space, a hyphen and `0`. The role Storage Blob Data Reader was enough to list and to read
  ([Data Lake run](../../spikes/results/data-lake-run.md#captures-files-in-data-lake-storage-gen2)).
- **`AvroDeflate`.** Two hubs were set to it, one on Premium and one on Standard, and Azure reported the setting. None of their 48 files was compressed: the headers name the codec `null`. We don't know why
  ([Data Lake run](../../spikes/results/data-lake-run.md#a-hub-set-to-avrodeflate), [run with a hub made again](../../spikes/results/hub-made-again-run.md#a-hub-set-to-avrodeflate-once-more)).
- **A hub deleted and made again under the same name.** Its numbers began at 0 again. The first 40 new events on each partition had the same offsets as the 40 old ones, number by number; all bodies had one length. Capture put the files of both into the same folders. With 10 events on a partition,
  starts at the saved numbers and offsets that we tried were refused. With 50, they gave the new hub's events ([run with a hub made again](../../spikes/results/hub-made-again-run.md#a-hub-that-is-deleted-and-made-again)).
- **A receiver that falls silent.** Without owner levels, a partition allows five receivers in one consumer group. In four rounds, a silent one still took up its place for about four minutes after its last byte to the hub, which had named an idle time of
  two minutes. When the connection to the hub was closed instead, the next one got in at the first try ([run with a hub made again](../../spikes/results/hub-made-again-run.md#a-receiver-that-falls-silent)).
- **A network rule and a missing role.** An account whose default is to refuse answered 403 `AuthorizationFailure`, with and without a role. An identity without a role
  got 403 `AuthorizationPermissionMismatch` when the account was open ([Data Lake run](../../spikes/results/data-lake-run.md#what-a-network-rule-answers)).
- **A file brought back from the archive tier.** Two small files, asked back with high priority, could be read after 50 minutes, with the same ETag and content
  ([Data Lake run](../../spikes/results/data-lake-run.md#how-bringing-a-file-back-from-the-archive-tier-ends)).
- **Values that stopped Capture.** In separate runs, with Capture windows of 60 seconds and empty
  windows written, that
  [decision 0019](../decisions/0019-event-fidelity-across-capture-and-the-hub.md) records: one
  `decimal32`, one `decimal64` or one character outside the basic plane (a code point above
  U+FFFF), sent as an application property or as the message body, stopped Capture for its
  partition. The hub accepted each event that held one. No stall ended by itself while watched. On
  20 December 2026, turning Capture off and on ended both stalls that a `decimal32` property had
  caused, and left holes between the files, which Capture had not filled by the end of the run; it was
  not tried on a stall that a message body caused.
  See [Known limitations and platform issues](known-limitations.md#the-capture-stall).
- **Retention.** On a hub with 1-hour retention, events were removed in steps about an hour
  apart, and the oldest retained event was up to about 1 hour 55 minutes old. Retention is not
  an exact age; readings every 10 minutes cannot show whether it is a strict minimum. In a later run the .NET library called a partition empty from 60 minutes after its last
  event on, and a receiver from the beginning still got the first event at 98 minutes ([Data Lake run](../../spikes/results/data-lake-run.md#a-partition-past-its-retention-time)).
- **Read speed.** On one partition, decoding included, a simple blob reader gave about 1.9 times
  the events per second of a tuned receiver from the .NET Event Hubs SDK on a Premium namespace,
  and about 25 times on a Standard one. The cause of Standard's larger ratio was not investigated
  ([spike B's results](../../spikes/results/spike-b.md)).
- **A start at an expired position.** With the Python SDK (`azure-eventhub` 5.15.1), a receiver
  started at a sequence number, offset or enqueued time older than the oldest retained event
  delivered from the oldest retained event, with no error.

## Assumptions and open questions

The design also rests on statements that no source above confirms. Each is to be checked in
the spikes, and the open questions about the platform will be tracked as issues.

- A ranged GET of roughly the first 64 KB of a blob reads its first record in the common case.
  An event can be larger than that, so 64 KB is a first estimate, and the reader reads further,
  in bounded steps, when the first record does not fit.
  In the files whose bytes were counted, the first record began between bytes 493 and 496, counted from 0
  ([block size run](../../spikes/results/block-size-run.md#where-the-first-record-begins)).
- Open question: whether the string formats of `EnqueuedTimeUtc` and `Offset` can vary, for
  example with the service's locale. The formats seen so far are under
  [Observed in the spikes](#observed-in-the-spikes).

## Sources

### Microsoft Learn

Microsoft Learn pages were read on 16 December 2026, except the emulator overview, read on
17 December 2026. The rules on readers in one consumer group were checked again on 23 December 2026.

- [Event Hubs Capture overview][capture]
- [Exploring captured Avro files][avro]
- [Enable Capture through the portal][enable]
- [Event Hubs quotas and limits][quotas]
- [Event Hubs features and terminology][features]
- [Event Hubs FAQ][faq]
- [`ReadEventOptions.OwnerLevel`][ownerlevel], .NET reference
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
  [KIP-1254: Kafka consumer support for remote tiered storage fetch](https://cwiki.apache.org/confluence/spaces/KAFKA/pages/399279678/KIP-1254+Kafka+Consumer+Support+for+Remote+Tiered+Storage+Fetch),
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
[ownerlevel]: https://learn.microsoft.com/dotnet/api/azure.messaging.eventhubs.consumer.readeventoptions.ownerlevel
[geo]: https://learn.microsoft.com/azure/event-hubs/geo-replication
[balance]: https://learn.microsoft.com/azure/event-hubs/event-processor-balance-partition-load
[parquet]: https://learn.microsoft.com/azure/stream-analytics/capture-event-hub-data-parquet
[arm]: https://learn.microsoft.com/azure/templates/microsoft.eventhub/namespaces/eventhubs
[emulator]: https://learn.microsoft.com/azure/event-hubs/overview-emulator
[event-hubs-classic]: https://learn.microsoft.com/rest/api/eventhub/event-hubs-management-rest
[event-hubs-rest]: https://learn.microsoft.com/rest/api/eventhub/
[partition-metadata]: https://learn.microsoft.com/rest/api/eventhub/get-partition-runtime-metadata
[kafka]: https://learn.microsoft.com/azure/event-hubs/event-hubs-quickstart-kafka-enabled-event-hubs
[grid-capture]: https://learn.microsoft.com/azure/event-grid/event-schema-event-hubs
[grid-delivery]: https://learn.microsoft.com/azure/event-grid/delivery-and-retry
