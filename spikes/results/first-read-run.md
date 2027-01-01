# First read run: Spruit's .NET code reads a partition from Capture's files and from the hub

> *One small Standard hub with Capture, 30 December 2026 (UTC). It was the first Azure run of the readers in Spruit's .NET library. **They read one partition from its files and went on in the hub, as one stream:** 12,432 events, each once and in order. Between the two parts came one more item, which reports the change. **They also read the files alone and the hub alone,** and resumed after a given event. We compared the events from the files with those of a separate decoder, and the events from the hub with those of Microsoft's library. It is one run without a reported error, and Rust took no part.*

The code was the .NET library at commit [`a0bb0842`](https://github.com/pcshrosbree/spruit/commit/a0bb08424eaf476e4ced37677dbab47f680d6236), its source compiled unchanged into a small test program. The library has no public way in to these readers yet. The programs and the raw records of this run are not published. What was expected was written down before the run.

## The results

| What Spruit read | Events | Files | Result |
| --- | --- | --- | --- |
| Partition 0, from Capture's files | 12,072 | 24 | Passed |
| Partition 1, from Capture's files | 72 | 23 | Passed |
| Partition 0, from the hub, from the beginning | 12,192 | – | Passed |
| Partition 0, from the hub, after event 6,000 | 6,191 | – | Passed |
| Partition 0, from the files into the hub | 12,432 | 30 | Passed |

The counts differ because the readings covered different partitions and starts, and more events were sent during the run.

**"Passed" means** that a reading had exactly the events expected for its partition and range, each once and in order. Their contents were those that we had sent, and every field that we compared was equal to the control's (see [How it was checked](#how-it-was-checked)). There was no error and no gap item, which is Spruit's sign that events may be missing.

## From the files into the hub

The reader opened the partition at its earliest event while about one event a second was being sent. The program only asked for the next item, and did nothing for the change itself.

- **The first events came from the files.** The reader listed 30 files. Before it gave their first event, it looked whether the hub held an older one, which it didn't. Then it gave the files' 12,207 events, numbers 0 to 12,206.
- **Then came one mode change,** from the files to the hub. Its reason was `caught-up`: the reader had come to the end of its list. It named event 12,206, the last one in those files, which the hub still had.
- **The other 225 events came from the hub.** By our clock, to about a second, 19 of them had been sent before the change and 206 after it.
- **The reader opened two AMQP receiving links:** one for the look at the hub's first event, and one for the live part.

## From the files alone

- **One file had 10,486,498 bytes,** just above the 10 MiB at which Capture was set to begin a new one. The reader fetched it in three parts. Every other file came in one.
- **Files without events** were 15 of the 24 of partition 0, and 16 of the 23 of partition 1. Capture was set to write them.
- **No part of a file had to be fetched twice.**
- **A list in several pages:** the test program read partition 1 once more and limited each page of the list to five names. The reader went through all five pages and gave the same 72 events. This was an extra reading. Spruit doesn't ask for such small pages by itself.

## From the hub alone

- **The first receiver** began at the start of the partition. It read what was there, waited two minutes in which nothing was sent, and then read 120 new events, about one a second. All came over one receiving link.
- **It read 12,192 events over that link.** Spruit's receiver settled each one at once, and went on beyond the AMQP session's first window of 5,000 transfers.
- **The second receiver** was given the number, the time and the offset of event 6,000, as Microsoft's library had read them. It gave the events from 6,001 on. For event 6,000, the file and the hub had the same time and offset.
- **What the hub answers when a link opens** was looked at once, with another program: the address was the one asked for, compared without regard to upper and lower case, and the hub confirmed the filter. Spruit's receiver ends the opening if the filter is missing or another one, or if the hub names another address.
- **The test program ended these readings,** and the one from the files into the hub, 30 seconds after the last event that was due. In that time, nothing more came.

## The files and the hub compared

For the first 12,072 events of partition 0, the two controls agreed in every field that we compared. So did Spruit's own readings of the files and of the hub.

## How it was checked

**The controls:** Microsoft's `Azure.Messaging.EventHubs` 5.12.2 read the hub, and a decoder in Python from [`spikes/capture`](../capture/) read the files. Each event was held against the control of the source that it came from, and its contents against the list of what was sent.

**The fields that we compared:** the sequence number, the offset as text, the enqueued time, the body, the properties, the partition key, the annotations, the message's other fields, and the names of values that Spruit leaves out. A field that the control didn't have had to be absent. We compared the values in the form in which Spruit gives them. Of the properties that we sent, it gives the boolean as a `long` and the timestamp as text ([decision 0019](../../docs/decisions/0019-event-fidelity-across-capture-and-the-hub.md)).

**Can the comparison fail?** It was given copies with one fault each: for example an event missing, doubled or out of order, one byte of a body changed, or a mode change one event too early. It named each fault at the right event. In each table of results, every expected value was also replaced by a wrong one, and all were reported.

**One thing is shared:** Microsoft's library and Spruit's receiver both use `Microsoft.Azure.Amqp` underneath. A mistake in that layer could show in neither. The files don't pass through it when they are read.

## What was run

- **The hub:** one Standard namespace with one throughput unit in West US 2, and one hub with two partitions. Capture wrote plain Avro every 60 seconds or 10 MiB, into an ordinary storage account. Whenever we looked, the last time after the last event had been sent, there was no sign that Capture had stopped.
- **The events:** 12,624, each sent once, and all accepted. 12,000 of them had a body of 1,024 bytes and came at about 700 a second; the others had 48 bytes. Six had one property each: a boolean, a long, a string, a binary value, a timestamp and a double. On partition 1, Spruit read only the first 72 of 192 events, and only from the files.
- **The reader's rights:** an identity of its own that held only Azure Event Hubs Data Receiver on the hub and Storage Blob Data Reader on the one container. It signed in with a certificate. A control tried both roles from the tenth minute after they were given, and they worked three times in a row.
- **The machine:** a Linux x86-64 workstation, not in Azure.

## What this does not show

- **Failures:** a connection that breaks, a refused request, storage that doesn't answer, an answer that is wrong or incomplete, or a token that has to be renewed.
- **A restart.** No checkpoint was saved or restored: the second receiver got its place from the control. After a restart, a program can get events again ([decision 0105](../../docs/decisions/0105-what-spruit-promises-about-delivery.md)).
- **The harder cases of the change:** a hub that no longer has the last event of the files, a hub with older events than the files, different offsets in the two, or a hub that is ahead of Capture for long. And there was no return from the hub to the files.
- **New files during a read.** At this commit, the reader listed the files once.
- **Other events and files:** partition keys, annotations or message fields that a sender sets, events sent over Kafka, or compressed files.
- **Other set-ups:** other tiers, regions and sizes, Data Lake Storage, or several partitions read at once.
- **The built package.** Only its source was tried.
- **Speed,** and long reads. Each reading took minutes at most.
- **Rust,** which has had [a first](rust-first-read-run.md) and [a second run](rust-second-read-run.md) of its own.
