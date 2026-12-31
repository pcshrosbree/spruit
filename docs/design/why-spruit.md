# Why Spruit

> *Spruit will read a partition of an event hub as one stream: older events from the files that Event Hubs Capture has written to storage, recent ones from the hub. At each switch it will check that the two fit together, and report a possible gap if the check fails and it cannot stay where it is. It will also merge several partitions into one order, and let a test stage a gap or a restart. It has no release yet. We plan that the first one can also send events, with an identifier and a counter in each.*

> **Status:** early development, with no release yet. So far, a program can read one Capture file, from a local disk or from its bytes, and the identifier and the number that a sender gave an event. It can also number the events that it sends with a client of its own. The rest of what this page says about Spruit is planned or not usable yet, and each part names its stage of the [roadmap](../../ROADMAP.md) if it has one. [What Spruit does not do](#what-spruit-does-not-do) has the limits, also for a program that needs only the events in the hub. What the page says about Microsoft's library was read in its documentation in December 2026.

## What Spruit is for

"Microsoft's library" here means the Event Hubs clients of the Azure SDK. Microsoft describes their core focus as to
["send and receive messages from an event hub"](https://learn.microsoft.com/azure/event-hubs/sdks).

[Capture](https://learn.microsoft.com/azure/event-hubs/event-hubs-capture-overview) is a feature of the service. It writes a hub's events to files in Azure Storage, in the Avro format. The hub deletes its events after the retention period, and the files stay as long as the storage account keeps them. For reading them, Microsoft
[points to Avro tools and Apache Spark](https://learn.microsoft.com/azure/event-hubs/explore-captured-avro-files). So a program that needs old and recent events reads two sources, and has to join them itself.

Spruit is designed to be that join: one stream for each partition, from the oldest event that either source holds to the newest.

**To see the difference in code,** read [the same tasks with both libraries](side-by-side.md), in C#, F# and Rust.

## What Spruit will add

### One stream over the files and the hub

The reader starts in the source that holds the first event asked for, moves from the files to the hub, and goes back if it has to. At each switch it [looks for the last event that it delivered](invariants.md), by its number, offset and enqueued time. If that event is there, Spruit takes the stream as unbroken. If only the offset differs, as on a hub with a second region, and the reader goes on by that event, a gap item says that the join is unproven ([decision 0098](../decisions/0098-when-only-the-offset-differs.md)). Two cases [remain open](#possible-gaps-are-reported). For a switch by choice, the reader needs an exact or probable match in the other source. If it finds neither, it stays where it is. One checkpoint serves both sources.

- **When:** stage 3.
- **The limit:** a live event is shown with the types that Capture keeps. So [some properties change their type or are left out](api.md#what-an-event-holds), and an unsigned 64-bit property above the largest signed number is dropped live, and comes from a file as a negative number.

### Possible gaps are reported

If the check at a switch fails, and the reader cannot stay with a source that holds its place, the program gets [a gap item](invariants.md) in the stream, or the read ends with an error. If the sequence number matches but the enqueued time differs, the reader reports the disagreement once. If only the offset differs, it reports each probable match that it uses to continue. Two cases remain open: a live reader checking the hub against itself, and a forced return to the files after a broken or silent link until the hub delivers events again ([decision 0098](../decisions/0098-when-only-the-offset-differs.md)). A gap item has the reason, and what is known on both sides. The program can stop at any gap. If the reader can go on, the program decides whether it should.

- **When:** stage 3.
- **The limit:** the item says that events may be missing. It does not bring them back, and cannot count them. And the reader reports only what it can notice. Between two files, it reports a possible gap if the numbers rise by more than one ([decision 0071](../decisions/0071-a-step-between-two-files-is-a-possible-gap.md)). That can be a false alarm, because a hub can skip a number. What is missing before the first file or after the last one can pass without a gap item. So can a loss inside a file or in the live stream, and a new history of the partition, as when a hub was made again under the same name ([decision 0105](../decisions/0105-what-spruit-promises-about-delivery.md)). At a jump in the numbers of the live stream, the reader normally asks the hub whether it has removed events there ([decision 0163](../decisions/0163-events-that-the-hub-removes-under-a-live-read.md)). After a silence, it looks for a later event: in the files if it may use them, and in the hub if they show none ([decision 0166](../decisions/0166-when-a-live-read-hears-nothing.md)). That finds some of these losses, not all.

### The files alone now, the hub later

A program that does not need the newest events can [read the files only](../decisions/0053-which-source-a-read-uses.md). It then opens no receiver on the hub and needs no consumer group, and [Capture does not use the hub's egress quota](https://learn.microsoft.com/azure/event-hubs/event-hubs-capture-overview).
If it needs newer events later, it stops, changes one setting and starts again from its last checkpoint, because [a checkpoint works with either source](../decisions/0029-positions-are-opaque-and-both-seam-checks-compare-three-fields.md). The code that handles the events stays the same.

Such a read can also list the files once when it starts, and [end by itself](../decisions/0064-a-read-can-end-when-it-has-caught-up.md) after the files on that list, as a nightly job needs. Events that Capture has not written yet are then missing. To go live later, such a program also takes that end out of its settings, since only a read of files can have it.

- **When:** stage 3.
- **The limit:** the program runs about one Capture window behind the hub. That is a target while Capture and storage are healthy, and not a bound. An event that never reaches a file is not read. A read that waits for new files may by default still ask the hub for its newest event, to notice that Capture has stalled. A program can forbid that, and then such a stall can go unnoticed. To go live later, the program's identity needs the right to read the hub.

### One Capture file, without Azure

A program can read the events of a Capture file on [a local disk](../decisions/0080-a-capture-file-is-read-from-a-local-disk.md) with a plain call, and in .NET also with an asynchronous one. It gives the path, and Spruit decodes one block at a time. Another plain call takes [bytes that the program already has](../decisions/0039-a-capture-file-in-memory-and-no-channels-in-the-api.md), such as a download. Both languages are also to read a file block by block from an open stream, in .NET also asynchronously ([decision 0082](../decisions/0082-more-ways-to-read-one-capture-file.md)). Reading the events as a stream like a partition's is planned too. All of them serve a tool, a test, or a function that starts for each new file, like the one in [Microsoft's tutorial](https://learn.microsoft.com/azure/event-grid/event-hubs-integration).

- **When:** both languages have the plain calls for a local disk and for bytes, and .NET has the asynchronous one for a local disk. Neither library has a release yet. The other calls are planned for stage 3.
- **The limit:** one file cannot show whether events are missing before or after it. And a partition's read cannot go on from a file's checkpoint.

### Tests that can stage a gap, a switch or a restart

With Microsoft's library, a test can [replace a client with a mock](https://learn.microsoft.com/dotnet/azure/sdk/unit-testing-mocking), or use [the emulator](https://learn.microsoft.com/azure/event-hubs/overview-emulator), which does not support Capture.

Spruit is to have [a testing package for .NET and one for Rust](../decisions/0060-the-testing-packages-and-their-reach.md). A test states which events a partition has, when Capture writes its files and when the program starts. The real reader then reads a simulated service in memory.

- **When:** planned for the first release. The roadmap has no stage for it yet.
- **The limit:** a simulation follows what is known of the service, and does not replace a run against Azure.

### Hours of a service, simulated

The simulation is to have a clock of its own. While nothing is left to do, the clock can move on to the next thing that happens. So a test can take a program through a long outage without waiting for it: events that expire in the hub, Capture that stops, a save that fails, each at a chosen moment.

- **When:** with the testing packages.
- **The limit:** it is made for tests. It is no model of how fast the service or your program is.

### Real messages, recorded for tests

A command-line tool is to [record a range of a partition](https://github.com/pcshrosbree/spruit/issues/155): each message as the hub delivered it, before Spruit decodes it. In a test, the tool can later play the recorded messages back to a Spruit reader in place of a hub. That differs from Capture, whose files [keep less than the hub delivered](../decisions/0019-event-fidelity-across-capture-and-the-hub.md).

With Microsoft's library for .NET, a program can turn an AMQP message [into bytes](https://learn.microsoft.com/dotnet/api/azure.core.amqp.amqpannotatedmessage.tobytes) and [back](https://learn.microsoft.com/dotnet/api/azure.core.amqp.amqpannotatedmessage.frombytes). In the Azure portal, [Data Explorer](https://learn.microsoft.com/azure/event-hubs/event-hubs-data-explorer) shows events, and downloads the payload of one. The program has to arrange the recording and the replay itself: we found no tool of Microsoft's for them.

- **When:** after the first version of the tool. The roadmap has no stage for the tool.
- **The limit:** it is made for tests. What form a recording has, and how it reaches the reader, are [open](https://github.com/pcshrosbree/spruit/issues/155).

### Several partitions in one order

Microsoft's Event Processor hands over events partition by partition, and [can process those of different partitions at the same time](https://learn.microsoft.com/azure/event-hubs/event-processor-balance-partition-load). Spruit will also [merge partitions into one stream](groups-and-merge.md), from several hubs, namespaces and subscriptions.
A replay of the same events from the same checkpoints gives the same order, unless the group has carried on without a partition that stalled.

- **When:** stage 4, so later than the reader itself.
- **The limit:** the order follows, for each partition, the latest time so far at which its hub took an event. Across hubs, these times come from different clocks. A quiet partition can hold the others back, unless you let the group [carry on without it](groups-and-merge.md#stall-policy).

### The same stream in .NET and in Rust

Both languages follow [one specification](../../spec/README.md) and already share test data for single Capture files, the files of a partition, file names, retries and storage's answers. From the same inputs, the two readers are to give the same events and gaps in the same order.

- **When:** stage 3 for one partition, stage 4 for groups.
- **The limit:** the two APIs are alike, but each follows the habits of its language, and one can have a call that the other lacks.

## What Spruit does not do

- **It has no release yet.** The note at the top says what exists so far, and each part above names its stage of the roadmap if it has one.
- **It can't send events yet.** Sending from .NET is planned for the first release, as [stage 6 of the roadmap](../../ROADMAP.md#6-an-identifier-and-a-counter-in-each-event). A program can send with Microsoft's library and read with Spruit.
- **It adds little if the events in the hub are enough** and a program needs nothing else from the list of [what only Spruit plans](#what-only-one-of-them-offers). If you tell Spruit that a hub has no Capture, it will [read only from the hub](../decisions/0063-a-hub-without-capture.md), as far back as the hub keeps events. Gap reporting, partition merging, the testing packages, recordings and the adapters still apply then.
- **It is for .NET and Rust only,** and in .NET at first for .NET 10 and .NET 11. The [second list below](#what-only-one-of-them-offers) names the languages and platforms that Microsoft's clients have and Spruit won't.
- **Speed is no reason to use it.** The design [does not depend on being faster](../decisions/0034-spike-b-does-not-decide-whether-to-build.md). [Performance](performance.md) has what was measured.

## What only one of them offers

"Not in Microsoft's library" means that we found nothing for it in the documentation. A program can always write the missing part itself, as [the first task](side-by-side.md#read-a-partition-from-its-oldest-stored-event-on) shows.

**Planned for Spruit, and not in Microsoft's library:**

| What | Stage | Source |
| --- | --- | --- |
| Read Capture's files, by themselves or in one stream with the hub | 3 | [Reader](reader.md) |
| Read the events of one Capture file, from a local disk or from its bytes | 3; the plain calls exist, and in .NET the asynchronous one for a local disk | [Decision 0039](../decisions/0039-a-capture-file-in-memory-and-no-channels-in-the-api.md), [decision 0080](../decisions/0080-a-capture-file-is-read-from-a-local-disk.md) |
| Resume a partition from one checkpoint, whether the last event came from a file or from the hub | 3 | [Decision 0029](../decisions/0029-positions-are-opaque-and-both-seam-checks-compare-three-fields.md) |
| Get an item in the stream, with the reason, when a switch or a resume goes on without having established continuity. The read can end with an error instead. If a resume cannot rule out a missing event because a file that may hold the checkpoint's event is damaged or archived, the read ends with that file's error instead, unless the program has chosen beforehand to resume past such files | 3 | [Invariants 5 and 7](invariants.md), [decision 0063](../decisions/0063-a-hub-without-capture.md), [decision 0076](../decisions/0076-a-resume-when-the-checkpoints-file-cannot-be-read.md) |
| Ask how far back the history goes in the files, and not only in the hub. For the hub, Microsoft's library gives [the first and the last sequence number](https://learn.microsoft.com/dotnet/api/azure.messaging.eventhubs.partitionproperties) | 3 | [Reader](reader.md#attaching) |
| Merge partitions of several hubs into one order, which a replay repeats if the group waited for every partition | 4 | [Groups and merge](groups-and-merge.md) |
| Test against a simulated hub with Capture, on simulated time | None named; first release | [Decision 0060](../decisions/0060-the-testing-packages-and-their-reach.md) |
| Record a range of a partition, message by message as the hub delivered it, and play it back to a Spruit reader in a test | None named; after the tool's first version | [Issue 155](https://github.com/pcshrosbree/spruit/issues/155) |
| Show events on the command line, from Capture's files or live, check the files and the set-up, and export a range for tests | None named | [Issue 155](https://github.com/pcshrosbree/spruit/issues/155) |
| Packages for F#, Reactive Extensions and [Trill](https://github.com/pcshrosbree/Trill) in .NET, and for Arrow record batches in Rust. Microsoft's .NET library works from F# too, and its Java client gives [a reactive stream](https://learn.microsoft.com/java/api/com.azure.messaging.eventhubs.eventhubconsumerasyncclient) | 5 | [Roadmap](../../ROADMAP.md#5-adapters) |
| Recover what can still be read from a damaged Capture file, with doubtful events kept apart. Apache's Avro Tools, to which Microsoft points, have [a repair command](https://avro.apache.org/docs/1.11.1/api/java/org/apache/avro/tool/DataFileRepairTool.html) for Avro files | None named; after the first release, or sooner if someone needs it | [Issue 147](https://github.com/pcshrosbree/spruit/issues/147) |

**Being looked into, and not promised:** a way to move from Microsoft's Event Processor for .NET ([#99](https://github.com/pcshrosbree/spruit/issues/99)), notices about what the reader is doing ([#109](https://github.com/pcshrosbree/spruit/issues/109)), a partition read from its Capture files without a hub to name ([#112](https://github.com/pcshrosbree/spruit/issues/112)) or in several copies ([#113](https://github.com/pcshrosbree/spruit/issues/113)), small messages packed into events ([#116](https://github.com/pcshrosbree/spruit/issues/116)), reading a folder of Capture files, or writing such files, for tests ([#119](https://github.com/pcshrosbree/spruit/issues/119)), and a server that lets Kafka clients read a Spruit stream ([#121](https://github.com/pcshrosbree/spruit/issues/121)).

**In Microsoft's library today, and not in Spruit:**

| What | Will Spruit have it? | Source |
| --- | --- | --- |
| Send events | Stage 6. In .NET, through Microsoft's own client; in Rust, [still open](../decisions/0125-spruit-can-send-events-and-number-them.md) | [Client library for .NET](https://learn.microsoft.com/dotnet/api/overview/azure/messaging.eventhubs-readme) |
| Java, Python, JavaScript, Go and C | Not planned | [Client SDKs](https://learn.microsoft.com/azure/event-hubs/sdks) |
| .NET Framework, through .NET Standard | No: [.NET 10 and .NET 11](../decisions/0005-dotnet-sdk-and-targets.md) at first | [Client SDKs](https://learn.microsoft.com/azure/event-hubs/sdks) |
| Share a hub's partitions among the instances of a program | Stage 4, by [groups of partitions](coordination.md) | [Partition load balancing](https://learn.microsoft.com/azure/event-hubs/event-processor-balance-partition-load) |
| Read a hub that has no Capture | Stage 3, [live only](../decisions/0063-a-hub-without-capture.md) | [Client library for .NET](https://learn.microsoft.com/dotnet/api/overview/azure/messaging.eventhubs-readme) |
| Give the AMQP message as the hub delivered it | [Later, as an option](../decisions/0019-event-fidelity-across-capture-and-the-hub.md) | [`GetRawAmqpMessage`](https://learn.microsoft.com/dotnet/api/azure.messaging.eventhubs.eventdata.getrawamqpmessage) |
| Connect [over WebSockets](https://learn.microsoft.com/dotnet/api/azure.messaging.eventhubs.eventhubconnectionoptions.transporttype) on port 443, with or without a proxy | Stage 3, [as two settings](../decisions/0101-how-spruit-connects.md). The one for a proxy comes first, with the read of files from storage. AMQP over TCP always connects directly | [Its connection options](https://learn.microsoft.com/dotnet/api/azure.messaging.eventhubs.eventhubconnectionoptions) |
| Connect to another address, such as a gateway | Stage 3, as a setting that works differently: [the certificate is checked against the namespace's name](../decisions/0101-how-spruit-connects.md), so one that is valid for the gateway's name alone is refused | [`CustomEndpointAddress`](https://learn.microsoft.com/dotnet/api/azure.messaging.eventhubs.eventhubconnectionoptions.customendpointaddress) |
| Sign in with a connection string | [Open](https://github.com/pcshrosbree/spruit/issues/34) | [Client library for .NET](https://learn.microsoft.com/dotnet/api/overview/azure/messaging.eventhubs-readme) |

Microsoft also has [a client for Rust](https://docs.rs/azure_messaging_eventhubs/latest/azure_messaging_eventhubs/). It sends and receives, and has an event processor. Its version is still below 1.0.

## How the two are related

- **Spruit's live reader is not built on Microsoft's Event Hubs client.** It is to speak AMQP itself, for two reasons ([decision 0018](../decisions/0018-dotnet-amqp-transport-microsoft-azure-amqp.md)):
  - It has to grant the link's *credit* itself, the number of events that the hub may send. So a slow program stalls the reader, and memory stays bounded.
  - It has to see every reconnect, to check its place again.

  In .NET, the closest class of Microsoft's client is [`PartitionReceiver`](https://learn.microsoft.com/dotnet/api/azure.messaging.eventhubs.primitives.partitionreceiver). It takes a start position, and [its options](https://learn.microsoft.com/dotnet/api/azure.messaging.eventhubs.primitives.partitionreceiveroptions) have an owner level and a prefetch count. But they have no setting for credit, and the class reconnects by itself.
- **In .NET it uses what lies beneath.** The live reader is to use `Microsoft.Azure.Amqp`, the AMQP library that Microsoft's client uses too. In Rust, Spruit has code of its own for AMQP, as far as a receiver needs it ([decision 0160](../decisions/0160-rust-speaks-amqp-itself.md)). Microsoft's own Rust client is to be looked at again when it reaches version 1.0 ([decision 0010](../decisions/0010-amqp-transport.md)).
- **You sign in with the same types.** Spruit takes [the Azure SDK's `TokenCredential`](../decisions/0059-a-hubs-settings-are-plain-data.md), so one credential will do for both.
- **Spruit is an independent open source project.** Microsoft neither makes nor supports it.
