# Hub run: starts at a time, a partition's range over AMQP, and what a reader finds when events are gone

> *One Standard namespace, 25 December 2026 (UTC), about 70 minutes of questions. **A start at exactly an event's enqueued time left that event out,** with four clients, and also in the form "at or after" (`>=`), which three of them have. Only for the partition's newest event did `>=` give the event itself. All 33 starts one millisecond earlier began with the first event at the chosen enqueued time. **The AMQP request for a partition's range** agreed with HTTPS and with Microsoft's .NET library in every comparison.
> **When the hub had removed events,** a start from or after a removed one gave the oldest event left. When nothing was left in a partition, none of the starts that we tried was refused. Nothing came. New receivers, started after the last number, then got the next event.*

What was expected was written down before the run. The tools that made it are not in the repository, and its raw records are not published.

**The four clients:** two small probes of ours, on Microsoft.Azure.Amqp and on AMQPNetLite.Core, which send a filter that we choose; and Microsoft's `Azure.Messaging.EventHubs` for .NET and `azure-eventhub` for Python, which don't show theirs. The .NET library stands on Microsoft.Azure.Amqp, so the four are not four independent ways.

## A start at an event's time

Three cases on one partition: an event that was alone with its enqueued time, one of a batch of 20 that all had the same time, and the partition's newest event. Where a start could only wait, we sent another event, and the next start then took that one as the newest. Each start was asked for exactly that time, for one millisecond before it, and for one after. In all, 99 starts. The table shows the first event that came.

| The start is at | "After" (`>`) | "At or after" (`>=`) |
| --- | --- | --- |
| One millisecond before the event's time | The event; of the batch, its first | The same |
| **Exactly the event's time** | The next event with a later time | **The next event with a later time. For the newest event: the event itself** |
| One millisecond after | The next event with a later time | The same |

- **It made no difference** whether the time stood in quotation marks in the filter, or which of the two .NET AMQP libraries sent it.
- **`azure-eventhub`** has both forms, and behaved as the table says. **`Azure.Messaging.EventHubs`** has one, `EventPosition.FromEnqueuedTime`. It behaved like `>` for all three events. [Its reference page](https://learn.microsoft.com/dotnet/api/azure.messaging.eventhubs.consumer.eventposition.fromenqueuedtime) says "on or after".
- **A start at the time of an event in a batch left out all 20 of them.**
- **Why the newest event is different,** we don't know. At exactly the event's time there were five starts with `>=` in each case, from different clients or in another notation, and all five agreed. We didn't ask for the same event again once it was no longer the newest.
- **In an earlier run, an inclusive start gave the event itself.** On 18 December, `azure-eventhub` was asked for exactly the time of the oldest event left, in one run, and gave that event ([spike C](spike-c.md#a-start-at-a-position-the-hub-no-longer-keeps)). We don't know why the answers differ.

A program that wants everything from a time on can ask for one millisecond earlier and leave out what is too early. All our 33 starts of that kind began with the first event of the chosen time.

## A partition's range over AMQP

`Azure.Messaging.EventHubs` asks a hub for a partition's properties over AMQP: a `READ` request to the hub's management node, for the type `com.microsoft:partition`. It isn't documented. Our probe asked in the same way.

| Field of the answer | On a partition with events | On one that never had an event |
| --- | --- | --- |
| `begin_sequence_number` | The oldest number | −1 |
| `last_enqueued_sequence_number` | The newest number | −1 |
| `last_enqueued_offset` | A string | The string `-1` |
| `last_enqueued_time_utc` | A timestamp | 0 milliseconds since 1970 |
| `is_partition_empty` | false | true |
| `begin_sequence_number_epoch`, `last_enqueued_sequence_number_epoch` | −1 | −1 |
| `name`, `partition`, `type` | The hub, the partition, `com.microsoft:partition` | The same |

- **Rights:** it was answered with a policy that may only listen, and for an identity to which we had given one data role on Event Hubs, Azure Event Hubs Data Receiver.
- **HTTPS worked with the same rights.** All 314 HTTPS questions of this run used the policy that may only listen, and all were answered. In the [renewal run](renewal-run.md#how-far-back-does-a-partition-go), an identity to which we had given the same role asked 38 times, and was always answered.
- **Not looked at:** a weaker right, and whether the identity had further rights on Event Hubs from elsewhere, such as from the subscription or a group.
- **The same answer in all ways:** HTTPS, the .NET library and our request were asked side by side, 20 times for each of three partitions. That makes 180 pairs of answers, and none differed in a number, an offset or a time, also where events were arriving. We took two ways of writing "no time" as the same: HTTPS gives the year 1 for a partition that never had an event, the other two give 0. HTTPS has no field for "empty". The median time, a new connection included, was 58 ms for HTTPS and 86 ms for each of the other two, from a workstation outside Azure.
- **It took no receiver's place.** Five receivers on one partition, in one consumer group, stayed open beside ten questions. A sixth receiver was refused. When one had left, another could open.
- **One pair of links went on for 12 minutes:** 25 questions, each with a fresh token, 15 of them after the first token had ended.
- **It doesn't say when the hub answered.** None of 43 answers had such a time. An HTTPS answer has a `Date` header ([renewal run](renewal-run.md#does-an-idle-partition-tell-the-time)).

## When the hub has removed events

One hub was set to keep events for an hour. Partition 1 of it got an event every 5 seconds. About 62 minutes after event 0, at one of our questions, events 0 to 20 were gone.

| Start by sequence number | The first event |
| --- | --- |
| From a removed event (`>= '10'`), all four clients | 21, the oldest one left |
| After a removed event (`> '10'`), all four clients | 21 |
| After −1, with our two probes | 21; before the removal, event 0 |

None of these starts was refused, and nothing but the number itself says that events are missing. That holds while events are left; for a partition without any, see [below](#when-nothing-is-left).

## The end of a partition

| Start by sequence number | What happened, with all four clients |
| --- | --- |
| From the next number, which the hub hasn't given yet | **Refused** (`com.microsoft:argument-error`) |
| After the last number | No refusal; it waits |
| From, or after, a number 1,000 beyond the last | **Refused** |
| On a partition that never had an event: from 0 | **Refused** |
| On the same: after −1 | No refusal; it waits |

With our two probes alone: a start at a time about an hour ahead was accepted and waited. A start from or after an offset that lies between two events gave the next event. One far beyond the last was refused.

**A refused start shows itself differently in each library,** in this table always with the same condition. Microsoft.Azure.Amqp throws an `AmqpException`. AMQPNetLite.Core throws nothing, and keeps the error. `Azure.Messaging.EventHubs` throws an `ArgumentException`, and `azure-eventhub` a `ConnectError`.

**"It waits"** means that the receiver was open and no event came for 30 seconds. `azure-eventhub` doesn't show whether its receiver is open, so for it we only know that nothing came and nothing failed.

## When nothing is left

Partition 0 of the same hub got 60 events within two minutes, and then none. Every two minutes it was asked for its range, and a receiver opened at the beginning, which is after offset −1.

| Minutes after the last event | What was seen |
| --- | --- |
| 58.4 | The last start at the beginning that still gave an event |
| 60.0 | `IsEmpty`, in the .NET library's answer, was true for the first time |
| 60.4 | The first start at the beginning that gave nothing, for a minute |

- **After that, no start was refused, and nothing came:** at the beginning, from and after the last number, from and after a removed one, each with all four clients. For `azure-eventhub` we again don't know whether its receiver was open.
- **The hub went on naming number 59** as both the oldest and the newest, though no event was left. The offset and the enqueued time of that event stayed in the answer too, unchanged, in all three ways of asking. **So a range from 59 to 59 doesn't mean that event 59 can be read.** A partition that never had an event answers −1 instead.
- **Then we started one more receiver with each client, after number 59, and sent event 60.** All four received it.
- **`IsEmpty`:** in the renewal run it was true [while events could still be read](renewal-run.md#isempty-was-true-while-events-were-left). Here nothing was read after it turned true, but the next look was 0.4 minutes later. So this run doesn't take the earlier finding back.

## What was run

- **The hubs:** one Standard namespace with one throughput unit, in West US 2, without Capture. One hub of 4 partitions, which keeps events for a day, and one of 3, which keeps them for an hour. The Kafka endpoint was on, as Azure sets it for this tier, and wasn't used.
- **The libraries:** Microsoft.Azure.Amqp 2.7.5, AMQPNetLite.Core 2.5.5, `Azure.Messaging.EventHubs` 5.12.2 and `azure-eventhub` 5.15.1.
- **The machine:** a Linux x86-64 workstation, not in Azure, with a synchronised clock. Other programs were running on it.
- **A check of the tables:** each expectation that was met was also replaced by a wrong one, and every wrong one was reported. In the table on the hub's own time nothing could be compared, because the field was never there.

## What this does not show

- Other tiers, regions and days, and partitions with much traffic. Most answers come from one partition each.
- A guarantee by the service. The request over AMQP isn't documented and can change without notice.
- What a start at exactly an event's time does when events arrive while the receiver opens.
- A start after a number that the hub had left out between two events. In the 263 events that we read one after another, 203 of one partition and 60 of another, the numbers rose by one. A number beyond the last one was refused.
- How the hub looks for a time when enqueued times go back within a partition. In those 263 events they didn't.
