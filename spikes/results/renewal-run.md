# Renewal run: renewing a token on an open link, and what the hub answers about its oldest events

> *Two Standard namespaces, one after the other, 24 December 2026. **A receiver link stayed open when its token was renewed:** with a shared access signature and with an Entra ID token, on two .NET AMQP libraries and one for Rust. Beside each, a link whose token was not renewed was closed 5 or 10 minutes after the token had expired. **A program can read how far back a hub's partition goes:** the oldest sequence number was the first event's in 167 of 168 comparisons, over HTTPS and with two of Microsoft's libraries. In the other one, the first event was sent between the two questions.
> **A start at an event that was already removed gave the oldest event left, without an error. `IsEmpty` was true for a partition that still reported 69 as its first sequence number and 149 as its last. Both events could be read.***

What was expected, and the rule for a verdict on renewal, were written down before the runs. Of the tools that made it, only [the Rust program](../renew-rust/README.md) is in the repository, and its raw records are not published, but for [36 events](../../testdata/pairs/README.md) of one partition, each as the message and in Capture's file.

## Token renewal

Each set had two links to the same partition, opened together. One got a new token at an interval. The other, the control, never got a second one. One plain event was sent every 30 seconds.

| Token | Library | Link without new tokens | Link with new tokens | Verdict |
| --- | --- | --- | --- | --- |
| Shared access signature (SAS), 10 minutes, renewed every 4 minutes | Microsoft.Azure.Amqp | Closed 599.8 s after the expiry | Open to the end of the watch, 25 minutes after its first token had expired | **Works** |
| The same | AMQPNetLite.Core | Closed 599.9 s after | The same | **Works** |
| The same | `fe2o3-amqp`, Rust | Closed 599.8 s after | The same | **Works** |
| Entra ID, one hour, renewed every 2 minutes | Microsoft.Azure.Amqp | Closed 300.1 s after | Open to the end, 60 minutes after | **Works** |
| The same | AMQPNetLite.Core | Closed 600.1 s after | The same | **Works** |
| The same | `fe2o3-amqp`, Rust | Closed 599.9 s after | The same | **Works** |

- **"Works" means:** the control was closed after its token had expired, with the hub's words about the token. The renewed link was open at the last look, more than 15 minutes after its first token had expired, and its newest token was valid then. It never went more than 65 seconds without an event, and at least two events came more than 16 minutes after that expiry.
- **This rule is not spike D's.** That one also asked for the condition `amqp:unauthorized-access`, which none of these controls showed.
- **Every token that was sent was accepted:** 9 on each renewed link with SAS, and 60 on each with Entra ID, the first one included.
- **All six controls ended with `amqp:link:detach-forced`,** and their connections were still open. Of the hub's text, our tools keep only the words that they know: "token", "renew", "unauthorized" and "claim". That the expired token was the cause is our conclusion from these words, from the time, and from the link beside it.
- **Each set ran once,** for 35 minutes with SAS and two hours with Entra ID.

So [decision 0018](../../docs/decisions/0018-dotnet-amqp-transport-microsoft-azure-amqp.md)'s fourth check is cleared for both .NET libraries. [Spike D](spike-d.md#token-renewal-no-verdict) had given no verdict. The Rust library passed the same test.

## How far back does a partition go?

About every two minutes for almost an hour and a half (75 minutes for the second row), four ways of asking gave the oldest sequence number of a partition that got an event every 5 seconds. Right after each answer, a receiver opened at the very beginning, and its first event was compared with that number.

| Asked with | Comparisons | The first event had the oldest number | Time for the answer, median |
| --- | --- | --- | --- |
| The documented HTTPS request, with SAS | 44 | 43; once the answer was −1, "no event yet", and then event 0 came | 62 ms |
| The same, as an identity to which we had given one data role on Event Hubs, Azure Event Hubs Data Receiver | 38 | 38 | 87 ms |
| `Azure.Messaging.EventHubs` 5.12.2 for .NET | 43 | 43 | 174 ms |
| `azure-eventhub` 5.15.1 for Python | 43 | 43 | 489 ms |

- **The answer gives the oldest event's number and the newest event's time.** To learn how old the oldest event is, a program has to read it, unless it is also the newest.
- **The number is as old as the answer.** Events can be removed before the receiver opens. That didn't happen here, but nothing rules it out.
- **The times are from a workstation outside Azure,** and each answer went to a program that had just started. They say little about a program that keeps its connection.

## When events are removed

The hub's retention was set to one hour. All five partitions were asked for their numbers every two minutes, for 84 minutes:

| Partition | What it got | Removed, seen between 16:46 and 16:51 UTC | Reported at the last question, 17:10 UTC |
| --- | --- | --- | --- |
| 0 | 150 events in 5 minutes, one more at 16:53 | 0 to 68 | 69 to 150 |
| 1 | One event every 5 seconds | 0 to 27 | 28 to 1008 |
| 2 | One event at 15:46, three at 15:56 | 0 | 1 to 3 |
| 3 | 20 events at 15:46 | 0 to 18 | 19 |
| 4 | Nothing | – | −1 and −1 |

- **We saw no event that was surely removed before its hour.** For 13 of the 117 removed events we can't tell, because their hour ended between two questions.
- **On each partition that received events, we saw the oldest number increase between just one pair of successive questions, by up to 69,** and then not for at least 20 minutes. At the last question, partition 0 still reported events that were 82 minutes old.
- **The last event of a silent partition stayed.** Partition 3 still reported event 19 when it was 84 minutes old. No partition that had had events was ever seen without one, so this run doesn't show what a reader finds then.

### A start at a removed event

At 16:52 UTC, partition 0 held 69 to 149. A receiver that asked for events from number 0 on (`>= '0'`) got **event 69 first, and no error,** with both .NET AMQP libraries. Neither link was seen to end before our tool began to close it. Nothing but the number itself shows that 69 events are missing. This was one moment on one partition. [Spike C](spike-c.md#a-start-at-a-position-the-hub-no-longer-keeps) had seen the same once, with one client.

### `IsEmpty` was true while events were left

At 16:52:01 UTC, `Azure.Messaging.EventHubs` reported `IsEmpty` as true for partition 0, with 69 as the first and 149 as the last number in the same answer. The same program then read event 69, and receivers on both AMQP libraries read events 69 and 149 in the next seconds. Two minutes earlier the flag had been false. In between, the hour of the last event had run out.

Its [reference page](https://learn.microsoft.com/dotnet/api/azure.messaging.eventhubs.partitionproperties.isempty) says that the property "indicates whether or not the partition is currently empty". We saw `true` once on a partition that had events; the partition that never got one was also reported as empty. It may mean that the last event is older than the hub's retention. **It didn't mean that nothing could be read.**

## Starts at the end of a partition

| Start | Asked | What came |
| --- | --- | --- |
| From the last number (`>= '149'`) | Before and after the removal | Event 149 |
| After the last number (`> '149'`) | The same, with AMQPNetLite.Core | Nothing for 60 seconds, and no error. Another receiver with the same start then got the next event, 150, when it was sent |
| From the last number + 1 (`>= '150'`) | Once with each .NET AMQP library | **Refused** both times; with AMQPNetLite.Core the link opened first and was closed at once |
| From the last number + 1,000 | 12 times, 8 of them with Microsoft.Azure.Amqp | **Refused** each time |

So a start "from" a number that the hub hadn't given out yet was refused at both distances that we tried. AMQPNetLite.Core showed the condition each time, `com.microsoft:argument-error`. With Microsoft.Azure.Amqp our tool recorded that the link was refused, but no condition; whether the library gives one is open.

## Does asking take a receiver's place?

**It didn't here.** A partition allows five receivers in a consumer group. With five open, ten questions over HTTPS and ten with `Azure.Messaging.EventHubs` were all answered, and all five receivers stayed open. A sixth receiver was refused with `amqp:resource-limit-exceeded`. When one had left, another could open.

## Does an idle partition tell the time?

**In the HTTPS answer, only its `Date` header moved with the clock.** Two idle partitions were each asked 20 times in 10 minutes. No field in the answer's body changed. The header has whole seconds. Three times we then asked, sent an event and asked again: no event had an earlier time than the `Date` before it.

## The same event, live and in Capture's files

All 1,027 events of partition 1 had the same sequence number, offset, enqueued time and id in three places: read live with Microsoft.Azure.Amqp, read live with AMQPNetLite.Core, and in Capture's files. None was missing and none came twice. Two decoders read the same from all 710 files.

## Three faults in our runs

- **The Rust sets needed a second sitting.** In the first one, our Rust program began in the clear and asked for TLS, but the hub's port 5671 expects TLS from the first byte. The short trial before the Rust sets also asked for an exit code that the program never gives in so short a time. Both were corrected, and the Rust sets ran later that day in a namespace of their own.
- **One question was asked too early.** Our driver was to ask for starts at the oldest, a removed and the newest number once the hub had removed something. It took the step from −1, the answer for a partition without events, to 0 for a removal, and asked after three minutes. Those answers say nothing about removed events. Only their refused starts are counted above, six of the twelve. The start at a removed event comes from the later questions on partition 0.
- **The same step was counted as a removal in two of the run's tables.** The numbers above leave it out.

## What stays open

A later run, the [hub run](hub-run.md), answers these three.

- What a reader finds when nothing is left in a partition, and how long that takes.
- A start after a removed number (`>`), and starts at a removed number with `Azure.Messaging.EventHubs`.
- The AMQP request for a partition's properties, which `Azure.Messaging.EventHubs` uses itself.

## What was run

- **The hubs:** two Standard namespaces with one throughput unit each, in West US 2, the second only for the Rust sets. In each, one hub of 8 partitions for the renewal, which keeps events for a day. And one of 5 partitions, which keeps them for an hour, with Capture every 60 seconds. It served the other questions in the first namespace, and we sent it nothing in the second.
- **The libraries:** Microsoft.Azure.Amqp 2.7.5, AMQPNetLite.Core 2.5.5, `fe2o3-amqp` 0.18.4, `Azure.Messaging.EventHubs` 5.12.2 and `azure-eventhub` 5.15.1.
- **The machine:** a Linux x86-64 workstation, not in Azure, with a synchronised clock.
- **A check of the tables:** each expectation that was met was also replaced by a wrong one, and every wrong one was reported.

## What this does not show

- Other tiers and regions, sending links, and a token that is renewed after its expiry.
- A guarantee by the service. "Works" says what happened on these links on that day. If a library had replaced a connection or link without saying so, our records wouldn't show it.
