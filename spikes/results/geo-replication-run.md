# Geo-replication run: reused sequence numbers, and different offsets in Capture's files

> *On 26 December 2026 (UTC), a small Premium namespace got a second region, and we forced three promotions to it while events were being sent. **Events that the hub had accepted were lost, and each of their sequence numbers was given to a new event.** The offset, the enqueued time and the epoch differed between the two in every case. **We also saw that, with a second region, the offset that a reader gets from the hub is not the one in Capture's files,** even for events that no promotion had touched. This was one run with one pair of regions: observations, not promises of the service.*

The run was made for [issue #15](https://github.com/pcshrosbree/spruit/issues/15). The programs that made it are not in the repository, and its raw records are not published. The counts of lost events, reused numbers and offsets below were made twice, by two separately written programs.

## What was done, and the words used here

- **Two hubs** of two partitions each, both with Capture, in one namespace. The *loaded* hub got a heavy load around each forced promotion and a light one around each planned one. The other, *lightly used* hub got a few thousand events before the promotions and a few afterwards.
- **Five promotions.** Three were forced, from West US 2 to North Europe. Between them, two planned ones returned the primary role to West US 2.
- **An event's identity** is a value in its body, so an event is recognised whatever its number is.
- **Two readings of each partition of the loaded hub** for each promotion. A *live reader* ran all through it. A *later reading* began afterwards, at an event from before, and went on to the newest event. The numbers in every later reading had no hole.
- **Lost** means: the hub had accepted the event, and the later reading does not have it.
- **The epoch** is the value of the annotation `x-opt-sequence-number-epoch`, which every event had that was read over AMQP here.

## Lost events and reused numbers

| Promotion | Events that the loaded hub accepted before, during and after it | Lost | Time until Azure showed it as finished |
| --- | --- | --- | --- |
| Forced, under a steady load | 247,502 | 94,985 | 23 s |
| Planned, under a light load | 17,603 | 0 | 45 s |
| Forced, as fast as the machine could send | 424,428 | 205,796 | 43 s |
| Planned, under a light load | 16,991 | 0 | 44 s |
| Forced, with a load on one partition only | 152,996 | 72,148 | 45 s |

- **The live readers had received all 372,929 lost events.** So a program could have acted on them. The live readers also received 400 events whose sender never got a clear answer, and these were gone afterwards too.
- **Under the number of each of these 373,329 events, the later reading has another event.**
- **No such pair had the same offset, enqueued time or epoch.** The times differ in whole milliseconds too. The new event always had the higher epoch and the later time.
- During the third forced promotion, the partition without the load lost nothing: all of its 3,207 accepted events were there afterwards.
- An event that was not lost kept its number, offset, time and epoch. That was so in 101,921 comparisons of an event read before a promotion and again after it.

An example: a live reader had read up to number 70,853 on one partition. After the promotion, the numbers went on from 22,910. Later a new event got the number 70,853.

**No documented guarantee was found** that a sequence number goes on naming the same event after a forced promotion. Microsoft's page on [geo-replication](https://learn.microsoft.com/azure/event-hubs/geo-replication#checkpointing-and-offset-management), read on 26 December 2026, says that a forced promotion can lose data, and that the offsets of that data can then differ between the regions. It does not mention sequence numbers.

## Capture's files and readers have different offsets

For each event that a reader got, the same event was looked up in Capture's files:

| Regions | Comparisons | Different number | Different time, in milliseconds | Different offset |
| --- | --- | --- | --- | --- |
| One | 18,400 | 0 | 0 | 0 |
| Two | 1,123,570 | 0 | 0 | 1,123,570 |

An event that was read several times counts several times. Another 259,485 readings were of events that are in no file.

- **With one region,** a reader's offset was a plain number, such as `4071000`.
- **With two regions,** it had three parts, such as `2:-1:3099`. In all 1,383,055 readings the second part was the event's epoch and the third its sequence number. The first was always `2`, for which we have no explanation. Microsoft's page does not describe the form. It says that checkpoints are written in a new format once there is a second region.
- **Events from before the change got a new offset too.** On the lightly used hub, 6,200 events were read before the second region was added and again afterwards. Only the offset was different.
- **Capture's files had plain numbers throughout.**

The hub's own answers about a partition don't agree on the form either. With two regions, we repeatedly asked the hub for the newest event's offset. Each answer that gave one was compared with the reader's offset for the same sequence number and enqueued time:

| Answer | Form | The same as a reader's |
| --- | --- | --- |
| AMQP management, `last_enqueued_offset` | Three parts | Yes, 1,450 of 1,450 |
| HTTPS, `LastEnqueuedOffset` | A plain number | No, 0 of 1,474 |
| Microsoft's library, `LastEnqueuedOffsetString` | A negative number | No, 0 of 1,570 |

Three more AMQP answers came without these fields. The plain number over HTTPS was not always that of Capture's files either: it was so in 358 of the 1,029 answers whose event is in a file.

In all 1,570 comparisons with two regions, the library returned the smallest signed 64-bit integer plus the sequence number, written as text. A maintainer of the library [says](https://github.com/Azure/azure-sdk-for-net/issues/65906#issuecomment-8125322366) that the value comes from the service, and that the library doesn't change it. We don't know why our plain AMQP client got another one.

## Starting again from a saved position

After each forced promotion, receivers were started at or after a saved position on both partitions of the loaded hub: the last event recorded when the library first opened the live reader's link again. Some readers received more old events before the library reported an error, in one case another 17,929. *At* a position asks for that event, *after* it for the next one. Each start was made with Microsoft's library and with a plain AMQP client that does not ask for the geo-replication feature.

**Once new events had reached the old number.** In five of the six cases the event of the saved position had been lost. Four starts by number and four by offset were made in each of the five:

| Start by | What came |
| --- | --- |
| Sequence number | 20 of 20: the new event under that number, or the one after it. No error |
| Offset, as the reader got it with two regions | 20 of 20: the first new event after the promotion |

In the example above, a start at number 70,853 gave the new event 70,853, and a start at the old event's offset gave event 22,910. So a reader that goes on by number alone passes over the new events 22,910 to 70,852 without an error, and over 70,853 as well if it starts after its number.

**Soon after a forced promotion,** ten starts were made on one partition, 30 in all. After the second forced promotion, they went by number 202,016, which is 100 higher than the 201,916 used for the later starts. 22 got nothing on an open link, 3 got an error, 4 got the event that they asked for, which had not been lost, and the outcome of 1 is not known. Whether a new event was there already can't be told, because some sends had no clear answer.

**A plain offset from before the second region** was still accepted while there had been no promotion: 8 of 8 starts got the event that they asked for. After the first forced promotion, 8 of 8 were refused with `com.microsoft:georeplication:invalid-offset`. Starts at the same events' three-part offsets worked, 8 of 8.

## What a reader sees of a promotion

- **An open link was closed** about 7 seconds after the request, with the condition `com.microsoft:entity-updated`. Six links were watched for this at the forced promotions, and all six were closed so. None was watched at the planned ones.
- **Microsoft's library opened its link again by itself,** and reported a general communication error only later. All ten live readers saw that, at forced and planned promotions.
- **The longest time without an event** was 54 to 62 seconds for seven of the ten live readers. For the other three it was 211 to 237 seconds. All three were on the same partition at the forced promotions. By the hub's enqueued times, 220 to 255 seconds passed there between the last event known to have been sent before the request and the first new one. So for part of each pause there may have been nothing to read.
- **New events had a higher epoch after every promotion,** planned ones included. It was −1 with one region and 2 for the first events with two; the highest was 10. It also rose between promotions. So a higher epoch alone does not mean that events were lost.
- **The AMQP management answer names the epoch of the newest event.** In the three cases where it is certain that no new event had come yet, it still named the old epoch.
- **The newest sequence number that the hub names went down** on all five partitions that lost events, but late. In the library's answers that took 65 to 73 seconds from the request. In the answers over HTTPS it showed on four of the five, once after more than four minutes.

## What Capture did

- **Capture went on after all five promotions.** The last accepted event was looked for in each of 33 stages, each partition counted on its own. 31 were listed in a file 4 to 60 seconds after they were sent. The other two were among the lost events.
- **Capture's files hold both histories.** They have 113,844 of the lost events, and new events under the same numbers. The offsets and the times in the files differ in every such pair.
- **The other 259,085 lost events were in no file** when the run ended, and neither were the 400 with an unclear send.
- **Some offsets occur twice in a partition's files.** We found 433 such pairs of events, 279 in one partition and 154 in another. The two events of a pair came from different histories, and had different sequence numbers and enqueued times. Once, the offset also fell from one file with events to the next, although the sequence number rose by one.
- **Five files begin at a number below the end of the file before,** one for each case of a partition that lost events in a promotion. Files without events are left out here. By name and by time, they come after it: their first event is at least 64 seconds later than its last one.
- **No file held lost events together with events of a higher epoch.** But the first file with lost events also held earlier events that were not lost, in all five cases. So to leave out every file with a lost event would leave out good events too.
- **We found no explicit mark of a promotion, a region or an epoch** in the 740 files. All have the same header fields, the same schema and the same fields in a record. The properties of 18 of the files, looked at in storage, name no region either.

## Two other observations

They are for [issue #12](https://github.com/pcshrosbree/spruit/issues/12) and have nothing to do with geo-replication.

- **A partition that had emptied.** On a Standard namespace that keeps events for one hour, 60 events were sent, and then none. From 60 minutes after the last one, a receiver was started from the beginning every two minutes. It got the first event, number 0, every time up to 104 minutes, and nothing at 106, 108 and 110. The library called the partition empty from the first of these starts on. In the end the hub named 59 as both its oldest and its newest number. The next event got number 60, and Capture stored it.
- **The hub's clock.** 400 times, an event was sent right after an answer of the hub over HTTPS. In 2 cases its enqueued time was earlier than the `Date` of that answer, by at most 3 milliseconds. So that `Date` is not a safe lower bound for the time of the next event.

## Where this touches Spruit's rules

This page changes none of them.

- **[Decision 0029](../../docs/decisions/0029-positions-are-opaque-and-both-seam-checks-compare-three-fields.md) and [ITEM-18](../../spec/stream-items.md#gap-items)** compare the number, the offset and the enqueued time of an event in the files and on the hub. With two regions, that check would have failed in every comparison made here, though it was the same event each time. Decision 0029 says that the check is looked at again if such a difference remains.
- **[Decision 0062](../../docs/decisions/0062-another-event-under-the-same-number.md)** left open whether a forced promotion gives a number to another event, and what follows if Capture's files hold both histories. In this run numbers were used again, and Capture's files did hold both histories.
- **The number and the time alone** would have told every pair apart. That does not show that they always do.

## How it was set up

- **The namespace:** Premium, one processing unit, asynchronous replication, the longest lag set to five minutes. For the emptied partition, a Standard namespace of its own.
- **Capture:** every 60 seconds or 10 MB, empty files included, set when each hub was made.
- **The loads:** batches of 100 events of 8 KiB, sent at 16 MB a second, then as fast as possible, then at about 41 MB a second. About 1.0, 1.1 and 0.4 GB had been accepted when the three forced promotions were asked for. A few small events a second went on beside them.
- **The machine:** a Linux x86-64 virtual machine in West US 2 with 4 cores.
- **The library:** Azure.Messaging.EventHubs 5.12.2 for .NET.
- **The lag, by Azure's own metric:** the largest of 102 values, one a minute, was 739 seconds, after the last promotion. Such values can't tell the lag at the moment of a promotion.

## What this does not show

- How many events another forced promotion would lose.
- That the offset, the time and the epoch always tell two events apart.
- That old and new events are always in separate files, or that files always come in this order.
- Synchronous replication, other regions, more processing units, the Dedicated tier, or a region that has really failed.
- What happens when the second region is removed, and whether the offsets then match again.
- Kafka clients, checkpoints written by Microsoft's processor, and other AMQP libraries.
