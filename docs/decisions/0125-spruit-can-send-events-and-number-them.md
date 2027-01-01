# 0125. Spruit can send events, and number them so that a reader notices what is missing

> *The hub's own numbers can't tell a reader for sure which events are missing or repeated. Spruit gets an optional writer that numbers its events, in the form of CloudEvents. A reader can use these numbers to recognise repeats and to report losses, but only for events that were sent this way, and it can't bring an event back. Nothing of this is built.*

- **Status:** Superseded in part by [0136](0136-only-the-same-event-is-left-out-as-a-repeat.md), [0140](0140-envelopes-counts-the-events-that-it-writes.md), [0150](0150-the-number-of-an-event-has-a-name-of-spruits-own.md), [0195](0195-a-writer-in-rust-sends-with-spruits-own-amqp-code.md) and [0196](0196-how-the-check-gets-its-events-and-what-a-program-can-save.md)
- **Date:** 2026-12-28
- **Deciders:** Peter Shrosbree
- **Adds to:** [0027](0027-core-packages-take-only-needed-dependencies.md) (three optional packages) and [0118](0118-where-faults-enter-and-what-an-incident-is.md) (a fifth place where faults enter)
- **Issue:** none

All names here are placeholders, but for *Envelopes* and those of other projects. *Documented* means that a page of Microsoft's says it.

## Context

**A reader alone can't notice every loss or repeat** ([decision 0105](0105-what-spruit-promises-about-delivery.md)). A sender that tries again can store an event twice, under two numbers. The hub's own numbers can have holes with nothing missing. After a forced promotion, the hub [can lose events and use their numbers again](../../spikes/results/geo-replication-run.md). Only the sender knows what it sent. So the sender has to number its events.

**What Microsoft documents, and what not:**

| Statement | Documented? |
| --- | --- |
| A batch is stored whole or not at all | [Yes](https://learn.microsoft.com/dotnet/api/azure.messaging.eventhubs.producer.eventhubproducerclient.sendasync) |
| If the hub's answer is lost and the sender tries again, the event can be stored twice | [Yes](https://learn.microsoft.com/azure/architecture/patterns/idempotent-consumer) |
| A partition is read in the order in which events arrived | [Yes](https://learn.microsoft.com/azure/event-hubs/event-hubs-availability-and-consistency) |
| Capture's record has a map of properties with `long`, `double`, `string` and `bytes` | [Yes](https://learn.microsoft.com/azure/event-hubs/explore-captured-avro-files) |
| Capture writes the properties, or the body, unchanged | Not found. For the values of text properties we have [measured](0019-event-fidelity-across-capture-and-the-hub.md) it. Names with a colon, as CloudEvents has them, are not measured |

*For example,* a sender stores events 1 to 5 and gets no answer for 6. It sends 6 again, and the hub now has it twice. Later the file with 4 is deleted. Today, a reader notices neither for sure. With this record, it reports 4 as missing and recognises the second 6.

## Decision

The readers are built first. The writer numbers its events for each partition by itself. Each stretch of numbers from 1 is a *run* (point 7).

### The format

1. **Every event that the writer sends is a valid CloudEvent,** by the [AMQP binding](https://github.com/cloudevents/spec/blob/ce%40v1.0.2/cloudevents/bindings/amqp-protocol-binding.md) of version 1.0.2, in its *binary* mode. The fields are application properties, and all of them are text. A reader also takes bytes that are text in UTF-8, since a value that was sent through Kafka's endpoint [arrives so](../../spikes/results/kafka-run.md#values-and-headers-sent-through-kafka). The body stays as the program wrote it. The writer never sends an event without a body: if the program gives none, it sends one of zero bytes.
2. **The profile is CloudEvents with stricter rules:**

   | Field | From | Rule |
   | --- | --- | --- |
   | `specversion`, `type`, `source`, `id` | CloudEvents | Required there. `source` names the sender. `id` is made from the run and the number, or is the program's own |
   | `sequence` | Its sequence extension | Required: 20 digits with leading zeros, from 1, without holes in one run. `sequencetype` is left out, since its one defined value has only 32 bits |
   | `partitionkey` | Its partitioning extension | The program's key, if it gave one |
   | `spruitrun` | Ours | The run: 128 random bits, as 32 hexadecimal digits |
   | `spruitconfirmed` | Ours | The highest number up to which the hub had confirmed everything when this batch was first sent, in the form of `sequence`. 20 zeros if that is none |
   | `spruitcheck` | Ours | The profile's version, and a CRC-32C over the fields that the check for losses uses |
   | `spruitended` | Ours | Only on a run's first event: how earlier runs ended (point 12) |
   | `spruitclosing` | Ours | Only on a closing event (point 13): `true` |

3. **The check value covers** `source`, `id`, `sequence`, `partitionkey` and our own fields but itself, each by its name without a prefix and its value as text. It doesn't cover the body or other attributes, which others may add on the way. It guards against damage and not against somebody who wants to deceive. The specification will fix its exact form.
4. **The writer puts `cloudEvents:` before each name,** as version 1.0.2 says. Microsoft's Web PubSub [does the same](https://learn.microsoft.com/azure/azure-web-pubsub/reference-cloud-events-amqp). A reader also takes `cloudEvents_`. The specification's main branch, not released yet, [allows both](https://github.com/cloudevents/spec/blob/main/cloudevents/bindings/amqp-protocol-binding.md) and says that `_` "SHOULD be preferred", since clients of JMS 2.0 can't use names with a colon.

   **A reader also takes `ce_`,** the prefix of the [Kafka binding](https://github.com/cloudevents/spec/blob/ce%40v1.0.2/cloudevents/bindings/kafka-protocol-binding.md), before all fields of point 2, ours among them. So a Kafka sender can number its events in its usual form. The check value is the same for all three prefixes, and different fields of one event can have different ones. If one name comes with more than one prefix, also with equal values, an event with a field of ours fails its check, and one without is an ordinary event.
5. **The writer refuses fields that would do harm,** before the event gets a number:
   - a character above U+FFFF, since one such character [stopped Capture](../design/known-limitations.md#the-capture-stall) for its partition;
   - text that CloudEvents forbids, such as control characters, an empty `id` or key, or a `source` that is no URI reference;
   - a content type, or a property `content-type`, that begins with `application/cloudevents`, since that would mean the other mode;
   - text that ends as Capture's own error text does, since Spruit's reader drops it (decision 0019, point 5).
6. **Other events stay as they are.** A partition can hold ordinary events, other CloudEvents and these, mixed. The check looks only at these. Envelopes takes an event for a CloudEvent if it has the four required fields and `specversion` is `1.0`. An ordinary event that has all this by chance is taken for one too. It loses nothing by that: its body and properties reach the program as they are, and without a field of ours there is no finding. If an event has a field of ours, but not all that point 2 requires, or another `specversion`, it fails its check, also if the check value is right.

   Envelopes reads CloudEvents in the binary mode alone for now, by the AMQP and the Kafka binding. The AMQP binding says that an implementation "SHOULD support both modes", so this is a gap that we choose. An event in the *structured* mode, with its envelope as JSON in the body, reaches the program whole and unread, as an ordinary event. The reader knows it by a content type, or a property `content-type`, that begins with `application/cloudevents`. That goes before everything else, whatever fields the event has.

### The writer

7. **A run is one writer, from its start on one partition.** It has a new random name and counts from 1. Nothing is saved across a restart of the process. Two writers are two runs, also if they use the same `source`. So `sequence` begins at 1 again within one `source`, and other tools must not order events by it across runs.
8. **The writer chooses the partition.** It asks the hub for the list when it opens. A key is mapped by a function that the specification will fix, the same in .NET and Rust. It can differ from the hub's own choice for that key. An event without a key goes to any partition that takes events.
9. **For each partition, one batch is under way at a time.** The next one goes out when the hub has confirmed this one. No writer ever has more than 16 under way, in later versions either. Meanwhile the next batch fills, up to a limit. When the limit is reached, the program waits. An event gets its run and its number when its batch goes out for the first time, and not before.
10. **A batch without an answer is sent again as it was,** with the same events, identifiers, numbers and `spruitconfirmed`. Spruit does the retries, with waits that are random by default and a strategy that the program can replace ([decision 0086](0086-a-program-can-bring-its-own-retry-strategy.md)). Where Microsoft's client does the sending, its retries are switched off.
11. **A send ends in one of three ways, and the program learns which:**
    - *Stored:* the hub has confirmed it.
    - *Refused before it got a number:* for example, the event is too large.
    - *Not known:* the program or its strategy has given up, or Spruit doesn't try again after this failure. A refusal by the hub counts here too, since an earlier try may have been stored.

    The writer takes a failure for the program's own cancellation only if the program has cancelled.

    After *not known*, the run on this partition has ended. The next event begins a new run, also one that was already waiting. If a later version has more batches under way, nothing new goes out after the first *not known* until each of them has ended in one of these ways. Then the run has ended.
12. **The new run's first event says how the old one ended:** its name, the number up to which it was confirmed, the last number that it used, and the numbers above the first and up to the second whose fate isn't known. Those in that range that it doesn't list were confirmed. If a run ends before its first event was confirmed, its successor also passes on what that run had to say about earlier ones. It names 8 runs at most, the latest ones, in the order in which they ended. If there were more, it says that, and the reader reports that the ends of earlier runs are *not checked*. The reader takes in what a run says about earlier ones once, and skips it in every other copy of that event (point 14).
13. **After an orderly stop, the writer can send a closing event,** if the program has asked for that. It has the run's next number, a `type` of its own and the JSON body `{}`, and goes out when everything before it is confirmed. So the reader treats it as every other event, and also knows that the run is over. A run that has sent nothing sends no closing event, with one exception: if there is an earlier run to name, the closing event is the new run's first event, with number 1, and names it. So it is too if the last batch ends as *not known* during the stop. The send of a closing event ends as every other one. After *not known*, no second closing event follows. If the closing event itself is lost, nothing shows that.

### The check

14. **For each run, the reader keeps a first number, the highest one, and the holes between them,** 16 at most. The first number is 1, until a hole is given up (point 17). It also keeps whether the run is closed, and whether it has taken in what the run says about earlier ones. A hole is a range of numbers that have not arrived. It stays in the list after it has been reported. The reader knows for each number in it whether that was reported, since one event can show a part of a hole to be missing, and a later one the rest.
15. **For each event that passes its check,** the first of 1 to 5 that fits applies, and then 6:
    1. If the reader doesn't hold its run, it takes the run into its list, from number 1. If the event's number is above 1, the numbers below it are a hole, and that is reported at once as *not checked*.
    2. If its number is higher than the highest, the numbers between the two are a new hole.
    3. If its number lies in a hole, it is new, and the hole gets smaller.
    4. If its number lies below the run's first one, the reader can't tell whether it has arrived before. The event is delivered.
    5. Otherwise it has arrived before. It is a *repeat*: Spruit leaves it out and counts it.
    6. Each part of a hole at or below the event's `spruitconfirmed` that was not reported yet is *missing*. The reader reports it at once.
16. **There are four findings.** Each names the run and the numbers, with two exceptions: *can't tell* names the event's place in the partition, since its fields can't be trusted, and "there were more runs" names the run that says so. Each is reported once. If the reader has forgotten a run, it can't remember what it reported, and any finding can come again for the same numbers:

    | Finding | When | What it means |
    | --- | --- | --- |
    | *Missing* | Point 15. Or a new run says that the hub had confirmed numbers of an earlier run, not below that run's first one, and they have not arrived | The hub had them, and they have not come up to here. A late second copy can still come, and is then delivered. There are false alarms ("What is not promised") |
    | *Given up* | A new run says so of numbers of an earlier run, not below that run's first one, and they haven't arrived | The sender doesn't know whether they were stored. They can still come, and are then delivered |
    | *Not checked* | The reader takes in a run at a number above 1, has given up a hole (point 17), hears of a run that it doesn't hold, or hears that there were more runs than could be named | Nothing is known about these numbers. They can lie before the start of the read, come later, or be missing |
    | *Can't tell* | An event has at least one of our own fields (point 2), and fails its check: the check value is wrong or absent, or points 4 and 6 say so | The event is delivered. Nothing that it says counts. From then on, each *missing* in that partition says that it may be such an event. The checkpoint holds this mark |

    What a new run says about an earlier one also goes into that run's list, if the reader holds it: its highest number becomes the last one that the run used, and what has not arrived is a hole that has been reported. If the reader doesn't hold the run, it takes it into its list in the same way, from number 1: all its numbers, up to the last one that the run used, are one hole, reported as *not checked*. So a late event fills its hole and is delivered, and a second copy of it is a repeat. A number that was reported once, as *missing*, *given up* or *not checked*, isn't reported again, also if several new runs name its run.

    The program supplies a function for the findings, as it does for gaps, and the function says whether to go on. The core's stream has no new item for a finding. A program that has to wait at one, for example to save a record of it, reads every item through Continuity instead. A finding is then an item of that package, in the same place, and the function isn't called. It is the same with gaps ([decision 0058](0058-a-run-and-how-it-saves-stops-and-fails.md)). In both ways, the finding comes before the event that shows it, and before any later one. What an event says about earlier runs comes first: that there were more of them, and then each run, in the order in which they ended. What it shows of its own run follows. Within a run, the lowest number comes first, and one finding covers as many numbers in a row as it can. If the function says stop, the read ends there with an error that carries the finding, as [at a gap](0058-a-run-and-how-it-saves-stops-and-fails.md). The event isn't delivered, so the last checkpoint lies before it, and after a restart its findings come again, if the read brings the same events.

    The check also tells how many events it has checked. If that is none, silence means nothing.
17. **The reader keeps 100 runs for each partition,** or as many as the program says, but at least 9: a new run and the 8 that it can name. A smaller number is refused. It first takes in everything that an event says, and only then forgets runs, until the limit holds. It never forgets the run of that event. Closed runs go first, then the others, and in each group the one whose last event lies furthest back. A repeat counts here as an event of its run. When a new run says something about an earlier one, that counts as an event of the earlier run just before the new run's own, since a late event of it is likeliest just then. If one event names several runs, the one that ended first goes first. Only a closing event closes a run. So a run whose successor has named it isn't closed, and neither is one that the reader knows only from there. If a forgotten run comes back, the reader treats it as one that it sees for the first time. If a run gets a 17th hole, also through what a new run says about it, the reader first reports what the event shows to be *missing* or *given up*. Then the run's first number moves above the lowest hole. What was not reported yet of that hole is *not checked*. The numbers in it and below it are no longer judged (point 15). Both limits, and the order in which runs are forgotten, are our choice and not measured.
18. **The checkpoint holds all this as it was at the checkpoint's event.** That is always an event that the program got, and never a repeat that was left out. Whenever a read of the partition begins again, the check goes on from the checkpoint and never from memory, also within one process. So the events delivered since the checkpoint don't count as repeats after a restart: the program gets them again, as [invariant 14](../design/invariants.md) says. Findings since the checkpoint come again in the same way. Both hold only if the read brings the same events again ("What is not promised").
19. **The hub's own numbers and Spruit's gap items stay as they are.** The check stands beside them. It joins nothing between files and hub, and changes no invariant.

### The packages

20. **There are three, all optional,** in both languages:

    | Package | What it does | Depends on |
    | --- | --- | --- |
    | `Spruit.Envelopes`, `spruit-envelopes` | Writes, reads and checks the fields | Nothing of Spruit's |
    | `Spruit.Continuity`, `spruit-continuity` | Numbers events; finds repeats and losses | Envelopes, and the core package |
    | `Spruit.EventHubs.Writer`, `spruit-eventhubs-writer` | Sends | The two above. In .NET also Microsoft's Event Hubs client; in Rust, what sends is open (below) |

    A program that only reads never gets Microsoft's client from them. Envelopes takes its fields through a small function that looks up a property by name, so it works with Microsoft's client alone. F# uses the C# packages.

    **In Rust, the client stands on parts that are not released.** `azure_messaging_eventhubs` 0.17.1 needs `azure_core` 1.2.0-beta.2 and `azure_core_amqp` 1.2.0-beta.3, and through the second `fe2o3-amqp` 0.18. Spruit's Rust reader uses `azure_core` 1.1.0 for storage. Cargo takes only one of the two into a program, so today **a program can't have both that client and Spruit's reader with storage.** Version 0.15.0, of June 2026, is the newest that fits. What the Rust writer sends with, this client or an AMQP sender of Spruit's own, is a decision of its own. It comes when Spruit's live reader in Rust can connect and sign in. When the Rust writer is released is open too.
21. **Sending is in scope from now on.** The [overview](../design/overview.md#out-of-scope-for-now) changes with the first code. In .NET, Microsoft's client does the sending, and Spruit gets no AMQP sender of its own. For Rust, that is open (point 20).

### Faults

22. **The writer has one place around a single try of a batch, where a layer for faults can stand,** and all its sends go through it. The layer has the four powers of decision 0118. *The reply is lost* is the case that this whole record is about. The second copy then comes from the writer's own next try, and never from the layer. The question for the list of partitions and the calls for tokens have such places too. Envelopes and the check send and store nothing. Each part shows this with a test when it is built.

## What is not promised

- **Nothing about events that were sent in another way.** It works for Spruit's writer and for any other sender that keeps to this format.
- **Nothing about the end of a run, until something later arrives.** *For example,* suppose that a forced promotion loses the newest events, 91 to 100, which the hub had confirmed, and that the reader had not read them. This is what we expect. Nobody has tried it ([#15](https://github.com/pcshrosbree/spruit/issues/15)).
  - *The writer goes on:* its next event says "confirmed up to 100", and the reader reports 91 to 100 as missing.
  - *The writer closes, or gives up and begins a new run:* the closing event or the new run's first event shows it too.
  - *The writer crashes, or never sends to that partition again:* nobody ever learns of it. A new process doesn't know of the old run.
- **No repair.** Spruit says what is missing. It doesn't fetch it.
- **No single effect.** A handler must still be safe to repeat.
- ***Missing* can be a false alarm,** in three cases:
  - *The reader comes into a run at the wrong place.* Suppose that the first event of a run that the reader sees, or sees again after it forgot the run, is a second copy, or stands behind a higher number of its run. The latter can happen only if several batches are under way. Then the events after it in number can lie before the start of the read, or have been delivered already. The reader can't tell, and reports them as missing.
  - *An event has lost its fields, or they are damaged, or its content type has become that of the structured mode (point 6).* It was delivered, but its number didn't count.
  - *The read after a restart isn't the same as the one before.* The check knows only what the checkpoint holds. Suppose that an event was delivered after the checkpoint. When the program starts again, its file is deleted, or a forced promotion has removed it. Or a file that couldn't be read before can be read now, and shows the loss before a later copy of the event comes.
- ***Missing* isn't the last word.** If the copy that the hub confirmed is lost, a late second copy can still come after the report. It is delivered.
- **What a new run says about earlier ones stands in one event.** If the hub confirmed that event and it is lost too, the reader says nothing about the earlier runs. (If the hub didn't confirm it, the next run passes on what it said, by point 12.) It reports the new run's beginning as *not checked* when a later event of that run arrives. If none ever does, as after a closing event, it says nothing at all.
- **Not every repeat is noticed.** If a run was forgotten, or a number lies in or below a hole that was given up, a second copy is delivered again. So is a copy whose fields are damaged or lost.
- **If a program sends the same content again after *not known*, both can be stored.** Spruit doesn't see that, because the numbers differ. If the program gives its own `id`, it can recognise the two by that.
- **If all fields of an event are lost on the way,** Spruit takes it for an ordinary event, and can report its number as missing although the event is there. If the fields of all events are lost, there is no finding at all. Only the count of checked events shows it.
- **Copies of a running process,** such as a restored snapshot, share a run. Two events can then have one number, and Spruit leaves one of them out.
- **Not for [compacted hubs](https://learn.microsoft.com/azure/event-hubs/log-compaction).** They go by the hub's partition key, which these events don't have, and they remove events on purpose.

## Consequences

- **A guarantee rests on what the reader can check itself.** If Capture changes a field that the check value covers, the result is *can't tell*. That Capture keeps text unchanged decides how often the check works, and not whether its answer is right. Lost fields are the exception (above).
- **It also helps on a hub without a second region.** The check sees a number that is missing inside a file or a live read. The reader alone can't, since a jump in the hub's own numbers says nothing there (decision 0105).
- **With one batch under way, a loss between two batches is reported with the next event. Inside one batch, it is reported with the next batch,** because only that says that the hub had confirmed the one before. With several under way, it is reported with the first event whose `spruitconfirmed` covers it. That can take longer, if an earlier batch has no answer yet. What is lost before the first event that the reader sees of a run is never *missing*, but *not checked*.
- **Each event grows by about 350 bytes,** counted on paper. A run's first event can grow by more.
- **The rate is one batch for each round trip and partition.** Microsoft's planning figure is [about 1 MB a second](https://learn.microsoft.com/azure/event-hubs/event-hubs-scalability#partitions) for a partition on Standard. With batches of up to 1 MB, that needs a round trip of less than one second. We have not measured one. A program that waits for each single event is slow. A lost answer holds up its partition for as long as one try may take.
- **An event has no partition key of the hub's:** Microsoft's .NET client [allows no key when the partition is named](https://learn.microsoft.com/dotnet/api/azure.messaging.eventhubs.producer.sendeventoptions.partitionid). A consumer finds it in `partitionkey` instead.
- **A Kafka consumer has to decode the fields.** Microsoft [describes how](https://learn.microsoft.com/azure/event-hubs/event-hubs-exchange-events-different-protocols#event-user-properties).
- **Several batches at once can come later without a new format,** because `spruitconfirmed` is there from the start.
- **The core has to offer one thing:** room in a partition's checkpoint for the data of an optional package. The core stores it with the position and gives it back unread, as it does with the offset. Its size needs a limit. By count, 100 runs take about 4 KB without holes, and about 30 KB if each has 16.

## Not settled here

- **A hub that moved to its second region ([#15](https://github.com/pcshrosbree/spruit/issues/15)):** whether `source` and `id` can join files and hub, and what the check says after a forced promotion. **Nobody has tried that.** We expect it to report events that the hub had confirmed and then lost. That is reasoning and no result.
- **Trace context.** Microsoft's .NET client writes it by itself, and its Rust client doesn't ([decision 0091](0091-what-spruit-does-for-traces.md)).
- **Whether "no retries" in Microsoft's clients always means a single try.** In a test against a counting server on one machine, it did: with 0 retries, both clients (.NET 5.12.2, Rust 0.17.1) sent once, whether the server stayed silent, detached the link, closed the connection, dropped it or answered "busy". With 1 retry, they sent twice, but for the silent server in Rust, where the time limit of the whole send came first. Not tried: a link that was lost before the send. A hidden second try would do no harm to the check, but the program's strategy and the layer for faults wouldn't see it.
- **What happens when partitions are added** while a writer runs.
- **A checksum of the body, compression, packing ([#116](https://github.com/pcshrosbree/spruit/issues/116)), large bodies stored elsewhere, and encryption.**
- **Which failures of a send allow another try.**

## Alternatives considered

- **CloudEvents in the body, as JSON.** The body is the firmer ground, but Capture's keeping of it isn't documented as a promise either. Every consumer would have to unwrap it.
- **A few properties of our own.** Smaller, and no other tool would know them.
- **One stream for each partition key.** The reader would need a number for every key.
- **A counter that the sender saves.** It costs a save before every send, and two writers by mistake would share numbers.
- **Microsoft's idempotent retries,** a [setting of .NET's buffered producer](https://learn.microsoft.com/dotnet/api/azure.messaging.eventhubs.producer.eventhubbufferedproducerclientoptions.enableidempotentretries). They make repeats much rarer, by its page, and don't rule them out. So a reader would still have to recognise repeats, and it would learn nothing of missing events. The setting is for the retries that the client makes itself, and here Spruit makes them, so that the program's strategy and the layer for faults see each try. The other .NET producer and the Rust client have no such setting in their documentation.
- **Several batches at once from the start.** Faster. But after a failed batch, later events can stand before earlier ones.
- **A set time before a hole counts as a loss.** It isn't needed, since each event says what was confirmed.
- **The last so many identifiers,** instead of one number for each run. It takes more memory and finds no loss.
