# Evaluate Spruit for your company

> *Spruit is a library for .NET and Rust that is to read each partition of an Azure event hub as one stream, from old events to live ones. The old ones come from Capture, the Azure feature that saves a hub's events to files in storage. This page is for people who decide whether a company can use it.*

> **In short:** there is no release yet, and Spruit has no public way yet to read from Azure. Today you can judge the design, the specification and the first code, and read a Capture file. You can't run Spruit in production.

The marks mean:

- **Built:** a program can use the feature today. For tests, dependencies and limits, the statement marked *Built* is true today.
- **Built, not yet exposed:** the code is in the libraries, with tests. There is no public API for it yet.
- **Designed:** a decision or a design page settles it. The code doesn't exist or isn't finished.
- **Open:** not decided yet.
- **In force:** a rule of the project, which holds now or from the first release on.

## What Spruit does

| What | State |
| --- | --- |
| Read the events of one Capture file, from a local disk or from bytes in memory, in C#, F# and Rust ([samples](../samples/index.md)) | Built |
| Read a partition as one stream, from its oldest Capture file to live events, with one saved position, a *checkpoint*, for both ([why Spruit](../../../design/why-spruit.md)) | Designed. *Built, not yet exposed:* a first version. In .NET, it can start at the earliest event, at a sequence number, at a time, at or after an offset, at the newest event, or from a checkpoint that names an event. In Rust, it can start at the earliest event, at a sequence number, at or after an offset, or from a checkpoint that names an event. Unless it starts at the earliest event, it holds all files that it begins with in memory. The [roadmap](../../../../ROADMAP.md#where-to-start) has each part |
| Merge partitions of several hubs into one stream ([groups and merge](../../../design/groups-and-merge.md)) | Designed |
| Share the work among several copies of a service, and store checkpoints ([coordination](../../../design/coordination.md)) | Designed. How a store refuses the writes of a former owner is open |

Spruit can't send events yet. For the first release, we plan that it writes an identifier and a counter into each event that it sends, and uses both when reading, to find missing and repeated events. Programs can use Spruit to read these fields. A program that sends events by itself can also use Spruit to number them and to make the fields. Of the search for missing and repeated events, a first step is *built, not yet exposed*. The format is that of CloudEvents ([decision 0125](../../../decisions/0125-spruit-can-send-events-and-number-them.md)). The first release requires a .NET writer. When a Rust writer will ship is open. The [roadmap](../../../../ROADMAP.md) has the order of the parts.

## Delivery

[What Spruit promises about delivery](delivery.md) has the whole promise, and what your part is. In short:

- **At least once from the last stored checkpoint,** as long as the partition's history is unbroken. Within one read of a partition, events come in order, and no sequence number comes twice. Let a checkpoint be saved only when the work for every event up to it is safe: otherwise a restart can pass over events without a report. After a restart, events since that checkpoint may come again. When a partition gets a new owner, two copies of a service can handle the same events for a while. So your code has to cope with a repeat. *Designed* ([invariant 14](../../../design/invariants.md)).
- **Possible gaps are reported.** If the reader's checks can't establish that the stream is unbroken where it goes on, an item in the stream says so. If a file that it needs to go on is damaged or archived, the read can end with an error instead. Some losses can go unnoticed: before the first file, after the last, inside a file or in the live stream, if a file appears late, or if the partition's numbers begin again. The design also [takes some things for granted](../../../design/invariants.md#what-the-invariants-take-for-granted). *Designed* ([invariants 5 to 7](../../../design/invariants.md)).
- **A merge gives the same order again** for the same events and checkpoints, as long as it waits for every partition. A partition without new events can hold it up without limit. If you let the merge go on without that partition, the order can differ the next time. Across hubs, the order may differ from the one in which things happened. *Designed* ([groups and merge](../../../design/groups-and-merge.md)).
- **A block of a file that can't be decoded gives no event.** Those of the blocks before it come first, and then the error. *Built* ([sample](../samples/keep-good-events.md)).
- **Capture itself has limits.** In our experiments, it changed or left out some values, and one value of each of three AMQP types stopped it for the partition. Events that it doesn't save are lost once the hub no longer keeps them. If you need every event exactly as it was sent, read the [known limitations](../../../design/known-limitations.md) first.

## Networks

In both libraries, AMQP over TCP is *built, not yet exposed*, and so is HTTPS for storage and for questions to the hub. In [one run on Azure](../../../../spikes/results/rust-first-read-run.md), Rust read files from a real storage account. In a [second one](../../../../spikes/results/rust-second-read-run.md), it read events from a real hub over AMQP. So far, only our own tests have shown its questions to the hub over HTTPS at work. WebSockets, proxies, private endpoints and gateways are *designed*. We haven't tried them yet. [Decision 0101](../../../decisions/0101-how-spruit-connects.md) has the details.

| Question | Answer |
| --- | --- |
| Which ports? | 5671 for live events, with AMQP over TCP. With a setting, AMQP runs over WebSockets on port 443. Storage and other HTTPS requests use 443 |
| A proxy? | An HTTP proxy that asks for no password, from the environment or from a setting. AMQP over TCP never goes through it, and a question to the hub that fails over HTTPS can be asked again that way. With WebSockets, all of Spruit's traffic goes through it, except to hosts that the settings leave out. The credential that you give to Spruit fetches its tokens itself, so set its proxy separately |
| A private endpoint? | The namespace keeps its name. Whoever looks that name up, Spruit or a proxy, has to get the private address |
| A gateway of your own? | Yes, if it passes the encrypted bytes on. Spruit always checks the certificate against the namespace's own name |
| A proxy that inspects TLS? | If it has a certificate for that name that the machine trusts, it can read the tokens and the events |
| Another Azure cloud, such as one for a government? | *Open* |

## Sign-in and rights

- **Microsoft Entra ID, with a credential that your program supplies,** best a managed identity. The addresses of the namespace and the container decide who gets the tokens, so take them only from a source that you trust. In Rust, the credential has to be made for the tenant of the storage account ([decision 0124](../../../decisions/0124-when-storage-refuses-a-token-or-a-token-has-run-out.md)). In both libraries, the sign-in to storage and to the hub is *built, not yet exposed*. Whether a key or a connection string can be used instead is *open* ([#34](https://github.com/pcshrosbree/spruit/issues/34)).
- **Read access is enough to read the events:** *Azure Event Hubs Data Receiver* on the hub, and *Storage Blob Data Reader* on the Capture container. Checkpoints need write access to a container of their own. If Spruit is to look up the settings of Capture by itself, it also needs a right such as *Reader* on the hub. Give it the settings, and it doesn't. *Designed* ([using Spruit safely](../../../../SECURITY.md#using-spruit-safely)).

## Security

- **What Spruit trusts, what it promises and what is left to you** is in the [security model](../../../design/security-model.md), with the state of each part and the open questions.
- **Files from others need care.** In our tests, crafted files of less than 1 MB needed almost 2 GB of memory in .NET, and about 700 MiB in Rust. Others may need more. Limit the memory of a process that reads such files. A Capture file has no signature, so whoever can write where it is stored can make up events. *Built* ([Capture files](../../../design/security-model.md#capture-files)).
- **Report a vulnerability in private.** The maintainer acknowledges it within 7 days, and sends news at least every 30 days until the report is closed. No date is promised for a fix. *In force* ([security policy](../../../../SECURITY.md)).
- **How to check which source a package was built from** is *open* ([packages](../../../design/security-model.md#packages)).

## What comes along

- **In .NET,** the Event Hubs package brings Microsoft's libraries for storage and for AMQP, also for a program that only reads local files. With what they need, these are 21 packages on .NET 10 and 13 on .NET 11, Spruit's own not counted. No public API uses them yet. *Built* (decisions [0099](../../../decisions/0099-storage-dependencies-logs-and-two-rules-for-retries.md) and [0018](../../../decisions/0018-dotnet-amqp-transport-microsoft-azure-amqp.md)).
- **In Rust,** the crate for Event Hubs brings about 125 to 140 other crates, depending on the system. Most of them come with the Cargo feature `storage`, which is on by default and brings Microsoft's storage library and an HTTP client. No public API uses the feature yet. On Linux and macOS, building them needs a C compiler. A program can turn the feature off, as long as no other dependency turns it on. Then 7 other crates are left. The crate also holds a copy of a decompressor, for which we follow security fixes by hand. *Built* ([packages](../../../design/security-model.md#packages)).
- **The core packages take a dependency only if they need it for their function,** or if it is small and widely used. Its licence is checked before it is added. *In force* (decisions [0027](../../../decisions/0027-core-packages-take-only-needed-dependencies.md) and [0003](../../../decisions/0003-licensing.md)).

## Monitoring

- **The reader of a partition reports metrics, log events and spans,** with names that .NET and Rust largely share. They hold no event body and no property, except for a sender's trace id, span id and flags, on a link between spans. All of them can name the hub, and only spans name the host that was asked. Logs and spans can hold sequence numbers. *Designed* ([telemetry](../../../design/telemetry.md)).
- **The storage library writes logs of its own.** In .NET, Spruit switches them off for the client that it makes. In Rust, your program chooses what to keep. Don't turn on that library's Cargo feature `debug`: if anything else in your program uses the library, which can include its credential, tokens can then appear in the log. In its own requests to storage, Spruit gives the library no token that it could read or print. *Designed* ([decision 0099](../../../decisions/0099-storage-dependencies-logs-and-two-rules-for-retries.md)).

## Versions and support

- **.NET 10 and 11 are tested.** For Rust, 1.100 is named as the oldest version, and the tests run with 1.100.1. *Built.*
- **From the first release on, only the newest version of each package gets fixes.** Before 1.0, a minor version may break programs, and the change log says how. A new minor version of a crate builds with the newest stable Rust and the two minor releases before it. *In force* ([decision 0102](../../../decisions/0102-which-versions-get-fixes.md)).
- **Spruit has one maintainer.** If the maintainer is away, merges, releases and official answers wait. The licences let anybody carry on from a copy. *In force* ([support](../../../../README.md#support)).

## Licences

- **.NET:** MIT. **Rust and everything else:** MIT or Apache 2.0, as you choose. A few files from others keep their own licence. *In force* ([licence](../../../../README.md#licence)).

## How to judge it for yourself

1. **Run a sample** on a Capture file of your own: [Print the events of a file](../samples/read-file.md). It needs no access to Azure.
2. **Read the fourteen rules** that the design follows: [the invariants](../../../design/invariants.md).
3. **Look up the reasons** in the [decisions](../../../decisions/README.md), and what we measured in the [results of our experiments](../../../../spikes/results/).
4. **Ask** what is missing here, with the [question template](https://github.com/pcshrosbree/spruit/issues/new?template=question.md).
