# Research: a Kafka facade

> *Could Kafka clients read events through Spruit, for example to test against Capture files? Not before Spruit has a
> reader that works from files alone. Then a small converter comes first, which lets a stock Apache Kafka broker replay
> the events. A server of Spruit's own comes only if a test needs what the converter can't give.*

> **Status:** research; not planned for the first release. Nothing here is built.

This page answers [#121](https://github.com/pcshrosbree/spruit/issues/121). A *facade* here is a small server that
speaks the Kafka protocol to clients and gets its events from Spruit's public stream. It would be an optional package
([decision 0027](../decisions/0027-core-packages-take-only-needed-dependencies.md)) and is not a connector
([decision 0007](../decisions/0007-connector-interface-stays-internal.md)).

Each finding is *measured*, *read* in the source linked, *inferred*, or marked *run*; the rest is a proposal. The facade research was
done on 22 December 2026, and its own probes used neither Azure nor the Event Hubs emulator. The emulator was
left out because using it means accepting [Microsoft's own terms][eula], and because a run on a real hub shows what the
service itself does. A run on a Standard hub on 23 December
measured several of the mappings below ([its results][run]). One reading from that run is not reported here.

## What comes first

1. **The reader.** It has to read Capture files without a hub ([#112](https://github.com/pcshrosbree/spruit/issues/112)),
   and the event model has to be settled ([#16](https://github.com/pcshrosbree/spruit/issues/16)).
2. **The converter.** It reads Spruit's public stream, maps each event to a Kafka record, and writes the log files of a
   stock Apache Kafka broker, which then serves them. The broker needs Java or a container, behaves like Apache Kafka and
   not like Event Hubs, and serves only what was converted.
3. **The server,** if a test needs to run without a broker, to see Event Hubs' own behaviour, or to follow a live
   stream. It would use the same mapping.

The converter comes before the server because it is less work (inferred, see the sizes below), and because a stock broker
already has mature consumer groups, which a server would have to build again for any test that uses them.

If another tool learns to load events with their offsets and times, Spruit may need neither the converter nor the server.

## What exists already

No tool that was found replays a Capture file with its original offsets and times.

| Tool | Licence | What it lacks |
| --- | --- | --- |
| [Event Hubs emulator][emulator] | [Microsoft's own terms][eula] | Capture (read). No documented way was found to load events with their offsets and times |
| [librdkafka's mock cluster][mock] | BSD-2-Clause | Offsets start at 0 and rise by the number of messages (read) |
| [kfake][kfake], in Go | BSD-3-Clause | A producer can't choose offsets or leave holes. Its data folder keeps offsets, in a private format (read) |
| [azemu][azemu], in Rust | Apache-2.0 | Capture; events are numbered from 0 (read) |
| [Apache Kafka][kafka] 4.4.0 | Apache-2.0 | A converter from Capture files. It serves a prepared log file as it stands (measured) |

**What was measured.** A log file written by hand held seven records at offsets 1000 to 1011, with five numbers missing. A
stock broker served it to the Java client 4.4.0 and to librdkafka 2.16.0. Both read back every offset, time, key, value
and header. Asked to start at the missing offset 1002, both went on from 1003. Both found an offset by time, and read
and committed in a consumer group. No Capture file was converted. The files went straight into the broker's data folder,
so a new version of Kafka could break this (inferred).

## The APIs a server would need

This set was enough for the same two clients, with the classic group protocol (measured, through a proxy that offered no
other APIs). It may not be the smallest: no run was limited to lower versions.

| For | APIs, with the version used |
| --- | --- |
| Partitions assigned by hand | ApiVersions 3, Metadata 5, ListOffsets 2, Fetch 6; Produce 3, offered but never called |
| A consumer group with one member | also FindCoordinator 1, JoinGroup 2, SyncGroup 1, OffsetFetch 3, OffsetCommit 3, Heartbeat 1, LeaveGroup 1 |

- **Heartbeat or LeaveGroup,** one at a time, could be left out in runs of a few seconds. A longer run needs Heartbeat
  (inferred).
- **The Java client asks for ApiVersions 5 first.** The proxy answered in the format of version 0, with the error
  `UNSUPPORTED_VERSION` and its list, and the client asked again with version 3. azemu reports that Event Hubs closes the
  connection instead.
- **librdkafka never fetched when Produce was not offered.** Its [source][feature] asks for Produce 3 or later before it
  reads the current record format. A read-only server would offer Produce and refuse any write.
- **Login was not tried.** It adds SaslHandshake, SaslAuthenticate and TLS.
- **Groups with several members** need more (inferred): waiting for all to join, passing on the assignment, checking
  generations, and dropping members that fall silent.

## How an event maps to a record

| Kafka | From the event | Source |
| --- | --- | --- |
| Offset | Sequence number, not the Event Hubs offset | Run. Microsoft's pages differ: [one][overview] pairs it with the Event Hubs offset, [another][lag] with sequence numbers |
| Timestamp | Enqueued time in milliseconds | Run |
| Timestamp type | `LogAppendTime` if the event has a binary `x-opt-kafka-key`, otherwise `CreateTime` | Run, by sending protocol: `LogAppendTime` through Kafka's endpoint, `CreateTime` over AMQP or HTTPS. The facade proposes using the binary annotation as a proxy for the sending protocol |
| Value | The body; a `null` body is a null value | Run; the general rule is proposed |
| Key | The annotation `x-opt-kafka-key` if the event has it as bytes, otherwise the partition key, otherwise null | Run. [Microsoft][key] says an AMQP partition key arrives as a header; it arrived as the key, with no such header |
| Header, from a standard property | Seven of them, such as `message-id` and `creation-time`, as text | [Microsoft][protocols]. azemu reports that the others are dropped |
| Header, from a binary or null application property | As it is if the event has a binary `x-opt-kafka-key`, otherwise its AMQP encoding | Run: a Kafka-sent header passes unchanged, and an AMQP binary or null property arrives AMQP-encoded. The facade uses the binary annotation as a proxy (proposed) |
| Header, from any other application property | The AMQP encoding of the value that Spruit delivers | Run measured the value as sent (a string; the `int` 1234 as `71 00 00 04 d2`). The common view can widen a number, so the facade's bytes can differ |

A binary `x-opt-kafka-key` is the signal the facade uses for an event sent through Kafka's endpoint ([decision
0045](../decisions/0045-the-event-model.md), point 2, whoever set the annotation); it is not proof of origin. An event sent through
Kafka's endpoint without a key carries no such signal and looks like any other, so the rules above give it the wrong timestamp type and
encode its headers, which Event Hubs would otherwise pass on as they are.

- **The common view is used, not the native one** ([decision
  0019](../decisions/0019-event-fidelity-across-capture-and-the-hub.md)). The native view has the original AMQP types and
  would give truer headers, but only for live events, so a record would change with its source. With the common view the
  record is the same from a file and from the hub, as far as 0019 promises that for the event. Its promise covers the
  storage mappings measured for events sent over AMQP, with a data body or a string as an AMQP value body. [Decision
  0045](../decisions/0045-the-event-model.md) adds events sent through Kafka's endpoint. The named exception is an unsigned 64-bit property
  above the signed maximum.
- **So header bytes can differ from what Event Hubs sends.** Capture has lost some types, such as integer widths,
  booleans and `float`, and has changed or replaced some values
  ([spike A](../../spikes/results/spike-a.md#what-capture-stores)). It stores an AMQP value or sequence body as an encoded
  section, so that value can differ too. Nothing is made up, and what is lost is documented.
- **A header sent twice reaches a Kafka consumer of Event Hubs with both values, but only the last reaches Spruit** (run). Event Hubs
  had already left the first out of the AMQP message and the Capture record, so a replay can't bring it back, and nothing shows that it is missing
  ([decision 0045](../decisions/0045-the-event-model.md)).
- **With `LogAppendTime`, a new batch starts when the millisecond changes,** because a client gives every record of such a
  batch the batch's time ([read][batch]). With `CreateTime`, each record has its own.
- **A gap item is not a hole.** A skipped sequence number doesn't by itself mean a loss, and stays a hole in the offsets.
  A gap item says that events may be lost. A record has no place for that, so by default the replay stops there with an
  error.

## What it asks of the rest of Spruit

These are proposals to the issues named, not changes to the design.

- **The event (#16):** give the bytes of `x-opt-kafka-key` alike from both sources, keep `null` and empty bodies apart, and say what a repeated property name does.
  [The event model](../../spec/event-model.md) now does all three (EVENT-12, EVENT-6 and EVENT-15).
- **Reading from files (#112):** give a partition's first and last sequence number, and the first event at or after a
  time, without reading everything. Give the files an end that a program can see. Accept a start at a sequence number
  that doesn't exist.
- **Files for tests ([#119](https://github.com/pcshrosbree/spruit/issues/119)):** the converter and the server depend on
  no writer. One that copies Capture should keep the sequence number, the Event Hubs offset, `x-opt-enqueued-time` in
  milliseconds, and `x-opt-kafka-key`. Added Avro fields for the original AMQP types would need a replacement decoder,
  because Spruit's own refuses such a file ([decision
  0037](../decisions/0037-which-capture-files-spruit-reads-and-a-replaceable-decoder.md)). A second file beside the first is
  another way. Either way, the event would need a place for them.

**Old files may not be readable at all.** [The 2019 sample][sample] has no `x-opt-enqueued-time`, and decision 0037 stops the read
when an event has no time in milliseconds. The [ten events](../../spikes/results/kafka-run.md) that Spruit sent through Kafka's endpoint in December 2026 all have it.

## One server, in Rust

Clients connect over a socket, so one server serves every language, and a second one would reach no new client.
So, unlike the reader, it would not be built in both .NET and Rust. The
maintainer prefers Rust, because a single program without a runtime is simple to deploy. The research found no decisive
advantage in either language:

| | .NET | Rust |
| --- | --- | --- |
| Protocol library, not tried | [Kafka.Protocol][fresa], MIT: generated messages for Kafka 4.4.0, and record batches | [kafka-protocol][kprs], MIT or Apache-2.0: has a feature for brokers, which reads requests and writes responses |
| Events ([decision 0036](../decisions/0036-who-owns-an-events-memory.md)) | By default, records with memory of their own | Views into a batch, enough to write a record from |
| Deployment | A package, or a self-contained program | A crate, or a program |

Rough sizes for either language, in lines of code without tests, inferred from azemu's code:

| Part | Lines |
| --- | --- |
| The mapping and the converter | 300 to 500 |
| A server for partitions assigned by hand, with the mapping done | 600 to 1,000 |
| Groups with one member, and committed offsets in memory | 300 to 500 more |
| Full rebalancing | about 700 more |

## A front end for a Basic hub

Basic has no Kafka endpoint and no Capture, and keeps events for one day at most.

- **For production: not worth building.** It would need producing, idempotent producers, lasting committed offsets, TLS
  and several instances. At [list prices][prices] for West US 2, a throughput unit costs 0.015 US dollars an hour on Basic
  and 0.030 on Standard, which has the endpoint. The list also has a meter for the endpoint, at 0.09 an hour; whether it
  is charged is not known.
- **For development, read-only and with one instance:** little more than the server above, if Spruit can read live only,
  which its design doesn't promise today. It can wait until someone asks for it.

Either one would share Basic's only consumer group with every other reader of the hub. The Kafka groups of its clients
would be its own.

## What is still assumed

The published results do not establish the mapping or behaviour for:

- standard properties as headers, or property types other than a string, a 32-bit integer, bytes and null;
- a value or a sequence body;
- batches, compression, idempotent producers or transactions;
- any Kafka client other than librdkafka, or the Premium and Dedicated tiers.

[emulator]: https://learn.microsoft.com/azure/event-hubs/overview-emulator
[eula]: https://github.com/Azure/azure-event-hubs-emulator-installer/blob/main/EMULATOR_EULA.md
[mock]: https://github.com/confluentinc/librdkafka/blob/4766328b7f3676c04a76c8713dbccdfc668e495b/src/rdkafka_mock.c
[feature]: https://github.com/confluentinc/librdkafka/blob/4766328b7f3676c04a76c8713dbccdfc668e495b/src/rdkafka_feature.c
[kfake]: https://github.com/twmb/franz-go/tree/3b178667b76603ee83ce81a1ea94cbdc3d64073b/pkg/kfake
[azemu]: https://github.com/tirthpatell/azemu/blob/ce6bda3e55ed97d9b8e5dac05b11392db23698eb/docs/services/kafka.md
[kafka]: https://kafka.apache.org/
[run]: ../../spikes/results/kafka-run.md
[batch]: https://github.com/apache/kafka/blob/eb827ff4edf8d616b28e5117c4fa468bd9b2d002/clients/src/main/java/org/apache/kafka/common/record/internal/DefaultRecordBatch.java
[overview]: https://learn.microsoft.com/azure/event-hubs/azure-event-hubs-apache-kafka-overview
[lag]: https://learn.microsoft.com/azure/event-hubs/monitor-event-hubs-reference#consumerlag
[sample]: https://markobigdata.com/2019/08/08/capturing-messages-in-event-hubs-to-blob-storage/
[key]: https://learn.microsoft.com/azure/developer/java/sdk/troubleshooting-messaging-event-hubs-producer
[protocols]: https://learn.microsoft.com/azure/event-hubs/event-hubs-exchange-events-different-protocols#event-user-properties
[fresa]: https://github.com/Fresa/Kafka.Protocol
[kprs]: https://github.com/kafka-protocol-rs/kafka-protocol-rs
[prices]: https://prices.azure.com/api/retail/prices
