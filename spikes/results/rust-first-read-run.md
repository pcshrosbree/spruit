# First read run for Rust: it reads Capture's files, and its receiver does not open

> *One Standard namespace, 31 December 2026 (UTC). It was the first Azure run of the readers in Spruit's Rust library. **From Capture's files, Rust read both partitions:** 12,145 events, each once, in order, and equal to those of a separate decoder. **From the hub, it read nothing.** Its receiver did not open in any of four tries, because the library refused one value in the hub's answer. So the reads from the hub, from the files into the hub, and past the end of a token failed. The library takes that value now, and in [the second run](rust-second-read-run.md), the receiver opened.*

The code was the Rust library at commit [`734e7b02`](https://github.com/pcshrosbree/spruit/commit/734e7b020a221b45a1ba415fb328140c1fee246e), compiled into a small test program. The library has no public way in to these readers yet. The programs and the raw records of this run are not published. What was expected was written down before the run.

## The results

| What Rust was to read | Events returned | Files listed | Result |
| --- | --- | --- | --- |
| Partition 0, from Capture's files | 12,072 | 25 | Passed |
| Partition 1, from Capture's files | 73 | 24 | Passed |
| Partition 0, from the hub, from the beginning | 0 | – | Failed |
| Partition 0, from the hub, after event 6,000 | 0 | – | Failed |
| Partition 0, from the files into the hub | 0 | 26 | Failed |
| Partition 1, from the hub, past the end of the first token | 0 | – | Failed |

**"Passed" means** that a reading had exactly the events expected, each once and in order, equal to the control's in every field that we compared, and with the contents that we had sent. There was no error and no gap item, which is Spruit's sign that events may be missing.

## Why the receiver did not open

An AMQP receiver and the hub agree on how messages are settled when a link opens. If the sender sends a message settled, it expects no word on it from the receiver.

- **Rust asked for unsettled messages** (`snd-settle-mode` 0). All four times, the hub answered that it settles each message as it sends it (`snd-settle-mode` 1).
- **The library took that for a broken answer** and closed the connection. The rest of the answer was as expected, as far as our record shows it: one filter, and names of the right length.
- **.NET's receiver asks for settled messages,** so [its first run](first-read-run.md) could not show this. The simulated hub in the Rust library's tests answered with mode 0, as Rust had asked, and one test even expected Rust to refuse mode 1.
- **The read from the files into the hub** gave no event either, though it had its files: it asks the hub for its first event before it gives anything.

The library has been changed since ([#656](https://github.com/pcshrosbree/spruit/pull/656)): it asks for settled messages, and takes them either way. When this page was written, that had met only the hub of our own tests. In [the second run](rust-second-read-run.md), a real hub settled its messages again, and Rust took them.

**Before that, all had worked:** the test program signed in with a certificate, and the hub took the first token on each of the four connections.

**The read that was to go on past the end of its first token** ended within seconds, while its receiver was being opened. That token was good for about an hour more. So the run says nothing about renewal.

## From the files

- **One file had 10,486,498 bytes,** just above the 10 MiB at which Capture was set to begin a new one.
- **Files without events** were 16 of the 25 of partition 0, and 17 of the 24 of partition 1. Capture was set to write them.
- **The two controls,** one for the files and one for the hub, agreed on the first 12,072 events of partition 0, which are all that the files had when Rust read them.

## What was seen of the hub beside the steps

Each of these was seen in this one run, and none decides about Rust's reader. The first two are about the second hub, which served only such questions; the other two are about the first.

- **A receiver that gave no more credit was ended by the hub.** A test program of ours, not Spruit's reader, took 20 events. Then it gave the hub no more link credit, which is the receiver's leave to send, and got no more events. 30 minutes later, the hub ended its link with `amqp:link:detach-forced`.
- **The hub's answer over HTTPS was never behind its receiver:** a receiver got an event, and the hub was asked at once for its newest sequence number. That was done for 100 different events, and no answer was below the number of its event.
- **One message sent twice was stored twice.** The two copies differed in sequence number, offset and enqueued time. The message's id, its property, its body and one more annotation were the same. The message was sent by two ordinary calls of `Azure.Messaging.EventHubs`.
- **Five more events were accepted,** and each is in a file of Capture's: three with one property each (an unsigned long of 2^63 + 1, a float and a double), one sent over HTTPS, and one sent over Kafka.

## How it was checked

**The controls:** Microsoft's `Azure.Messaging.EventHubs` 5.12.2 read the hub, and a decoder in Python from [`spikes/capture`](../capture/) read the files. Each event was held against the control of its source, and its contents against the list of what was sent.

**Can the comparison fail?** It was given copies with one fault each, and named each at the right event. In the table for the files, every expected value was also replaced by a wrong one, and all were reported. For the readings from the hub that check could not be made, since nothing in them was as expected.

## What was run

- **The hubs:** one Standard namespace with one throughput unit in West US 2. The first hub had two partitions and kept its events for one day; Capture wrote plain Avro every 60 seconds or 10 MiB into an ordinary storage account. The second had two partitions, kept its events for one hour, and had no Capture.
- **The events:** 12,385 to the first hub for the steps, 12,000 of them with a body of 1,024 bytes and the others with 48. Six had one property each. All were accepted. 12,145 of them were there when Rust read the files by themselves; the other 240 were sent for the read from the files into the hub. Two receivers had ended before all of their events were sent: the 120 for the read from the beginning of partition 0 were not sent at all, and of the 1,440 for the read past the end of a token only the first was. The five events and the message sent twice came on top.
- **The reader's rights:** an identity of its own that held only Azure Event Hubs Data Receiver on the two hubs and Storage Blob Data Reader on the one container. Three rounds of checks worked before the first event was sent.
- **The machine:** a Linux x86-64 workstation, not in Azure.

## What this does not show

- **Anything about Rust's reads from a hub,** but that the receiver did not open: no live event, no start after a known event, no change from the files to the hub, no renewed token.
- **What a receiver gets that has fallen behind the hub's oldest event.** That was to be looked at with the receiver that the hub ended.
- **Harder cases of the files:** a list in several pages, files that come during a read, or more than fits in memory. At this commit, the reader held the files of a read in memory.
- **Failures in storage:** a refused request, storage that doesn't answer, or a wrong or incomplete answer.
- **Other set-ups:** other tiers, regions and sizes, Data Lake Storage, compressed files, or the built package.
- **Speed,** and long reads.
