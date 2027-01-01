# Second read run for Rust: it reads from the hub, and on from Capture's files

> *One small Standard hub with Capture, 31 December 2026 (UTC). **The readers in Spruit's Rust library received events from a real hub for the first time.** In their [first run](rust-first-read-run.md), the receiver had not opened. This time it opened at once, and all six readings passed. Rust read a partition from the hub alone, and then from Capture's files on into the hub, as one stream of 12,432 events. It also read two events that were too long for one AMQP frame. On the other partition, it went on reading past the end of its first access token. In each reading, every event expected came once and in order, and equal to the control's in every field that we compared. It is one run on one hub, and nobody broke a connection in it.*

The code was the Rust library at commit [`fc3c0326`](https://github.com/pcshrosbree/spruit/commit/fc3c032697db08be7ffba0020b4c4e0122d3528f), compiled into a small test program. The library has no public way in to these readers yet. The programs and the raw records of this run are not published. What was expected was written down before the run.

## The results

| What Rust read | Events | Connections to the hub | Result |
| --- | --- | --- | --- |
| Partition 0, from the hub, its first 12 events: does the receiver open? | 12 | 1 | Passed |
| Partition 0, from the hub, from the beginning | 12,192 | 1 | Passed |
| Partition 0, from the hub, after event 6,000 | 6,191 | 1 | Passed |
| Partition 0, from the files into the hub | 12,432 | 2 | Passed |
| Partition 0, from the hub, two events of 100,000 bytes | 2 | 1 | Passed |
| Partition 1, from the hub, past the end of the first token | 523 | 1 | Passed |

The counts differ because the readings covered different partitions and starts, and more events were sent during the run.

**"Passed" means** that a reading had exactly the events expected, each once and in order, equal to the control's in every field that we compared, and with the contents that we had sent. There was no error and no gap item, which is Spruit's sign that events may be missing. The longest wait for an event that was due was about two seconds. The test program ended each reading.

## The receiver opens now

In the first run, the hub had answered that it settles each message as it sends it, which means that it expects no answer to it. The library took that for a broken answer. [#656](https://github.com/pcshrosbree/spruit/pull/656) changed that.

- **The hub answered the same way again** (`snd-settle-mode` 1), on every link for events. This time, Rust took it.
- **The messages came as the hub had said:** each was marked as settled. Each of the two long events came in two frames, and only one of the two had the mark. Where we looked at the frames themselves, it was the first.
- **The delivery tag was empty,** a binary value of 0 bytes, and the message format was 0. That holds for every message that began in the first three frames with a message on each connection; we looked at no others. The second frame of a long event had neither.

## From the files into the hub

Rust opened the partition at its earliest event while about one event a second was being sent.

- **The first 12,192 events came from Capture's files,** numbers 0 to 12,191. Rust's first list had 31 files. Before it gave the first event, it looked whether the hub held an older one, which it didn't.
- **Then came one mode change,** Spruit's item for the change from the files to the hub. It named event 12,191, the last one that had come from the files. At this commit, the library gives only that number; the direction and the reason were filled in by the test program.
- **The other 240 events came from the hub.** By our clock, to about a second, 33 of them had been sent before the change and 207 after it.
- **Rust opened two connections to the hub:** one for the look at its first event, and one for the live part.

## From the hub alone

- **The first long reading** began at the start of the partition. It read what was there, and waited two and a half minutes in which nothing was sent to that partition. Then it read 120 new events, about one a second.
- **The second** was given the number, the time and the offset of event 6,000, as Microsoft's library had read them, and gave the events from 6,001 on.
- **The two long events** had bodies of 100,000 bytes. Rust's receiver takes frames of up to 65,536 bytes, and this hub named the same limit for itself. It sent each event in two frames, and Rust gave both events whole.

## Past the end of the first token

- **One connection stayed open for 75 minutes.** Its first token lived for 60 minutes, so the connection outlived it by more than 15 minutes. For 75 minutes, one sender sent an event about every ten seconds. The longest wait for an event was about a second, counted from the start of the reading for those that were there already.
- **The hub took three different tokens on that connection.** To see a renewal early, the test program told the library that the first token would end after six minutes. The library handed over the second token a minute after the first. It handed over the third about five minutes before the second one ended.
- **A link beside it was never given a new token.** It belonged to another test program, on Microsoft's AMQP library. The hub ended it 300 seconds after its token had ended, with `amqp:link:detach-forced`. Rust's connection, which had new tokens, went on.

## How it was checked

**The controls:** Microsoft's `Azure.Messaging.EventHubs` 5.12.2 read the hub, and a decoder in Python from [`spikes/capture`](../capture/) read the files. Each event was held against the control of its source, and its contents against the list of what was sent. For the first 12,072 events of partition 0, the two controls agreed in every field that we compared. Rust speaks AMQP with code of its own, so it shares no AMQP library with the control.

**The fields that we compared** are those of [.NET's first run](first-read-run.md#how-it-was-checked), in the form in which Spruit gives them. Two were left out there, since each reader fills them in by itself: whether an event came from a file or from the hub, and its time for the merge. The first of the two was used in another way, to check the change from the files to the hub.

**Can the comparison fail?** It was given copies with one fault each, and named each at the right event. In each table of results, every expected value was also replaced by a wrong one, and all were reported.

## What was run

- **The hub:** one Standard namespace with one throughput unit in West US 2, and one hub with two partitions. Capture wrote plain Avro every 60 seconds or 10 MiB, into an ordinary storage account. Whenever we looked, there was no sign that Capture had stopped.
- **The events:** 12,957, each sent once, and all accepted. 12,000 of them had a body of 1,024 bytes, two had 100,000, and the others 48. Six had one property each.
- **Not repeated:** in this run, Rust didn't read the files alone. It had done that in its first run.
- **The reader's rights:** an identity of its own that held only Azure Event Hubs Data Receiver on the hub and Storage Blob Data Reader on the one container. It signed in with a certificate.
- **The machine:** a Linux x86-64 workstation, not in Azure.

## What this does not show

- **A connection that breaks.** At this commit, Rust opens the hub again after a break. Nothing broke in this run, so that was never needed.
- **Rust's question to a silent hub.** When no event comes for a while, the library asks the hub over HTTPS how far the partition goes. During the two and a half quiet minutes, it fetched a second token for the hub that it didn't use on its connection. That would fit such a question. But the test program couldn't see whether one went out, or what the hub answered.
- **Whether Rust read every file that it could have.** At this commit, it looks for new files once it has read those that it listed, and the run doesn't tell whether that brought any. It could also have overlooked a new file and taken those events from the hub. No event would have been missing then, and we would not have noticed if the change still came at the end of a file.
- **A restart from a checkpoint,** or a start at a time or at an offset alone.
- **The harder cases of the change:** a hub that no longer has the last event of the files, a hub with older events than the files, or a hub that is ahead of Capture for long.
- **Other set-ups:** other tiers, regions and sizes, Data Lake Storage, compressed files, or the built package.
- **Speed,** or a read that goes on for days.
- **Later versions of the library.** What has been added since the commit above has met only our own tests.
