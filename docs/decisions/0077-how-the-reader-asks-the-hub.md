# 0077. How the reader asks the hub how far a partition goes

> *Sometimes the reader needs to know how far a partition goes, without reading an event. It is to ask the hub with one short request. There are two ways: over HTTPS, which Microsoft documents on old pages, and over AMQP, the protocol that brings live events, which Microsoft's own library uses and we found no document for. Spruit is to have both in the end, each as the fallback for the other. The first version has HTTPS alone, and no fallback.*

- **Status:** Accepted
- **Date:** 2026-12-24
- **Deciders:** Peter Shrosbree
- **Supersedes in part:** [0052](0052-the-consumer-group-of-a-live-read.md) (point 6) and [0053](0053-which-source-a-read-uses.md) (points 9 and 14), where they say that the consumer group has no effect on a read of files only. It settles what 0053 (point 10) left open, and adds a use to the answer time of [0067](0067-the-readers-set-times.md) (point 1)
- **Issue:** [#28](https://github.com/pcshrosbree/spruit/issues/28) and [#12](https://github.com/pcshrosbree/spruit/issues/12)

## Context

**What the question is for.** The answer has the numbers of a partition's oldest and newest events, and the offset and enqueued time of the newest. No event is read this way. Other records use the answer:

- to notice that Capture has stalled, and to tell that from a partition that is only quiet ([decision 0053](0053-which-source-a-read-uses.md), points 10 to 12);
- to know how far behind the hub the reader is, before it goes from the files to the hub (0053, point 2);
- for a start at the newest event of the hub, if a run has to save its place there ([decision 0066](0066-a-checkpoint-can-hold-a-start.md), point 4);
- to restart although the file with the program's last event cannot be read ([decision 0076](0076-a-resume-when-the-checkpoints-file-cannot-be-read.md), point 3);
- to tell a program how far the partition goes, as the reader last heard ([decision 0056](0056-a-wait-limit-and-how-far-behind-a-read-is.md), points 10 and 11).

**What Microsoft says about the HTTPS request:**

- It is a [`GET`](https://learn.microsoft.com/rest/api/eventhub/get-partition-runtime-metadata) to the namespace's own address, `<namespace>.servicebus.windows.net`. The page gives the newest event's offset and time under version `2015-01`, which its example uses. The example is dated 2016.
- The page that lists it has ["(classic)" in its title](https://learn.microsoft.com/rest/api/eventhub/event-hubs-management-rest). It carries a notice that "Classic" management APIs are "obsolete and retired".
- The [overview](https://learn.microsoft.com/rest/api/eventhub/) says that those APIs have `management.core.windows.net` in the address, and that Event Hubs has none of them.

**What we conclude:** the notice is about other requests, and not about this one. Microsoft does not say so in as many words.

**What we know about the AMQP request:** Microsoft's .NET library `Azure.Messaging.EventHubs` asks this way. We know the request from its source, at version 5.12.2. We found no document that describes it.

**We found no promise that either request will stay.**

**What our runs showed** ([renewal run](../../spikes/results/renewal-run.md) and [hub run](../../spikes/results/hub-run.md), on Standard namespaces, 24 and 25 December 2026):

- In 60 rounds of questions side by side, both ways gave the same numbers, offsets and times. For a partition that never had an event, each writes "no time" in its own way.
- Both worked with a policy that may only listen, and for an identity to which we had given one data role on Event Hubs, Azure Event Hubs Data Receiver. We did not check whether that identity had other rights, and tried no weaker right and none for one consumer group alone.
- Neither took the place of a receiver.
- The answer does not show that an event can still be read. When every event of a partition had expired, the hub went on naming the last one.

## Decision

1. **There are to be two ways to ask, each the fallback for the other.** We found no promise for either. One is documented and looks old. The other is in use, and we found no document for it. Two ways limit the risk of depending on one.
2. **HTTPS is built first, and alone.** The way over AMQP comes with the live reader. It counts as a way only when it is built and tested. Until then a question has one way and no fallback, and the documentation says so.
3. **Which way comes first, once there are two.** For each partition of a read, a question begins with the way that last brought a valid answer. Until one has, it begins with AMQP if the read has an AMQP connection open that serves that hub, and otherwise with HTTPS. Until a way has brought a valid answer for that partition, a read of files only never opens an AMQP connection for the first try. If AMQP last brought a valid answer, the reader opens a connection again if it needs one. A question without an answer changes nothing in this.
4. **When the other way is tried,** once for each question:

   | What happened | The other way |
   | --- | --- |
   | No connection, or it broke | Yes |
   | The hub does not know the request or its version, or says that something does not exist, but not what | Yes |
   | The hub says that the consumer group does not exist | No. The program has to act |
   | The hub reports an internal error | Yes |
   | An answer that is not valid (point 7) | Yes |
   | The hub refuses the right | No. The program has to act |
   | The hub is too busy | No. Asking again at once makes that worse |
   | Any other failure | No |

   "Does not exist" can mean the request, the event hub or the consumer group. If the hub does not say which, the reader tries the other way, and never another group. An answer to a request that names no group does not show that the program's group exists.

   A refusal ends the question, whichever way came first. A program with the right for one group alone could then be left without an answer, although the other request might work. Nobody has tried such a right yet. The result can change this rule.
5. **Both tries together have one [answer time](0067-the-readers-set-times.md),** which begins with the first try, its connection included. If the question belongs to a check that has an answer time already, that one counts. An answer that has arrived by its end counts. If the first try uses all of it, there is no second.
6. **If there is no answer, the rule that asked says what follows.** The reader reports the reason for each try that it made: beside the error, if the read ends with one because the answer is missing, and otherwise in a warning, also if the read ends normally. The error itself stays the one that the rule names, such as the file's error in decision 0076. No key, no token and no text of the answer is in the report.
7. **An answer is input from outside.** Its size is limited before it is decoded. It is valid only if it is the answer to this request, and its fields fit together. For a partition that has had events, the oldest and the newest sequence number are not negative, the oldest is not greater than the newest, and the newest event has an offset and a time that can be used. "Never had an event" counts only if both sequence numbers, the offset and the time all have the values that this request gives for that. Both ways then give the same result. A mixture is not valid. A valid answer goes to the rule that asked, also if it contradicts a checkpoint: that is for the rule to judge, and no reason to ask the other way. The reader never takes a flag such as `IsEmpty` as a sign that nothing is there ([renewal run](../../spikes/results/renewal-run.md#isempty-was-true-while-events-were-left)).
8. **The HTTPS request names a consumer group:** the program's own, if it has set one, also for a read of files only, and otherwise `$Default`. The reader joins no group with it. A read of files only need not have a group set, with a coordinator either. A read that can go live has to name one if there is a coordinator, as before (0052). The AMQP request, as we know it, names none.
9. **Asking is the driver's matter, and not one of the reader's rules** ([the reader](../design/reader.md#the-rules-and-the-driver)). The rules see an answer or none, and never which way it came. So a driver that has only one of the two ways follows the same rules.
10. **The documentation gives the reason for HTTPS where a program meets it:** at the setting that lets a read of files only ask the hub. For the first version it says:

    > Spruit asks the hub over HTTPS which event is the partition's newest, because Microsoft documents that request, and because a read of files only then needs no AMQP connection. The request is old: Microsoft lists it on a page marked "(classic)", and does not say how long it will stay. For now, Spruit has no other way to ask.

## Consequences

- **In the first version, an answer needs HTTPS access to the hub,** on port 443. A read of files only can go on without it, but for the restart of decision 0076. If the program forbids the question, it needs the storage account alone, as before.
- **The first version is as exposed as HTTPS alone.** If Microsoft ends the request before the other way is built, there is no answer. A read of files only then goes on, and may not notice that Capture has stalled. A restart that needs the answer follows decision 0076, point 4 or 5. A run that has to save the hub's newest event at its start cannot begin (decision 0066, point 4).
- **Later, the fallback helps if one request alone fails** and the hub can be reached the other way. It does not help against a refused right, or a hub that is down.
- **The fallback adds no package.** The AMQP library belongs to the Event Hubs packages, which every program installs ([decision 0027](0027-core-packages-take-only-needed-dependencies.md)). It can cost a second connection, also for a read of files only.
- **There will be two ways to build and to test.** Each needs tests with answers that are cut short, too large, or for another partition.

**Not settled here:**

- **Whether to change point 3 later, so that AMQP is the first try.** Microsoft's own library uses it, so it may be supported for longer than the HTTPS request. Unless that is decided, point 3 holds once both ways are built and tested.
- **How often the reader asks,** which is [#40](https://github.com/pcshrosbree/spruit/issues/40).
- **What to try before the first version:** what the hub answers to a consumer group that does not exist, to a version that it does not know, and to a right for [one consumer group alone](https://learn.microsoft.com/azure/event-hubs/authorize-access-azure-active-directory#resource-scope). With such a right, `$Default` could be refused, so point 8 names the program's own group.
- **A page in a browser.** Whether it can use either way is not known.

## Alternatives considered

- **HTTPS alone.** The least work, and all that the first version has. But if Microsoft ends the request, every program needs a new version of Spruit before it gets an answer again.
- **AMQP alone.** Microsoft's own library uses it today. But we found no document for it, and a read of files only would open an AMQP connection for one question. By the order of the work it would also come later.
- **Microsoft's library for the question.** It would follow Microsoft's changes. In .NET it uses the same AMQP library as Spruit ([decision 0018](0018-dotnet-amqp-transport-microsoft-azure-amqp.md)). But the Event Hubs client and its own handling of connections would come on top, for one request.
