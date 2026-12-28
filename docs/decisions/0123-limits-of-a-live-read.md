# 0123. Limits of a live read

> *Whoever may send to a hub decides how many properties a message has and how large it is. If a message has more properties than Spruit takes, a gap item comes in the event's place. For Capture's files nothing changes. Each receiver is bounded by events and by bytes. If a single message is larger than its limit, the read ends with an error that names the limit. The values for what may wait come later, from measurements.*

- **Status:** Accepted
- **Date:** 2026-12-27
- **Deciders:** Peter Shrosbree
- **Adds to:** [0110](0110-when-a-live-reads-connection-to-the-hub-breaks.md) (points 7 and 10) and [0113](0113-a-live-message-that-is-wrong-inside.md) (what it leaves open about limits)
- **Supersedes in part:** 0110 (point 7), since a message with too many properties no longer ends the read; 0113 (point 9), since a file can refuse the same event; and [0045](0045-the-event-model.md) (point 7) and 0113 (point 13), for an annotation whose value is null
- **Issue:** [#20](https://github.com/pcshrosbree/spruit/issues/20), one part

Spruit reads nothing from a hub yet, so "Spruit does" means the design.

## Context

**Every buffer has to be bounded** ([invariant 13](../design/invariants.md)). For a live read, no record says by what. 0110 says only that the read ends if the hub's answer breaks one of Spruit's limits.

**Microsoft documents a limit in bytes.** An event, or a batch of them, has [at most 256 KB on Basic, 1 MB on Standard and Premium, and 20 MB on Dedicated](https://learn.microsoft.com/azure/event-hubs/compare-tiers#quotas). The 20 MB are for [newer Dedicated clusters, up to a value that is set there](https://learn.microsoft.com/azure/event-hubs/event-hubs-quickstart-stream-large-messages). We found no limit on the number of properties.

**So a message can have very many properties.** By calculation, 1 MiB has room for about 44,000 properties with a key and a text of 10 characters each, for about 178,000 of the shortest if all keys differ, and for 350,000 if they repeat. That is if the whole message were properties. In memory, short properties take far more room than in the message: about 30 times as much in .NET, also by calculation.

**A Capture file has such a limit already:** 16,384 entries in each of an event's two maps ([CAP-31](../../spec/capture-file.md#limits)). If an event has more, the read ends with an error. This number is a first guess, and can still change ([#20](https://github.com/pcshrosbree/spruit/issues/20)).

## Decision

### Too many properties

1. **Spruit takes at most as many application properties of a message, and as many annotations, as it takes for an event in a file:** 16,384 each today. There is one setting for both sources, and if #20 changes the default, it changes for both. A program will be able to raise it (0037, point 4).
   - *What counts:* every entry of the application properties, and every annotation but three kinds: the sequence number, the offset, and one whose value is null. A file doesn't have those three among its annotations. Spruit passes over an annotation whose value is null at once, also when it looks for a key that comes twice. The sequence number, the offset and the enqueued time are the exception: if one of them comes twice, it can't be used, also if one of the two is null.
   - *What doesn't:* what is inside a list or a map.
   - If Capture leaves out something else, the same event can still be within the limit in the file and beyond it on the hub.
2. **If a message has more, a gap item comes in the event's place,** with the reason `event-unreadable`. All that 0113 says of such an item, in its points 2 to 9, holds here too. If number, enqueued time or offset can't be used, the read ends with an error.
3. **Spruit looks for these three in all annotations,** also beyond the limit, by the rules of 0113. It keeps no more entries than the limit allows.
4. **The log says that it was the limit,** with its name and value. The item itself doesn't. If a message has too many properties and is wrong inside as well, the stream is the same whichever Spruit meets first. The log names the one that it met.

### The same event in a file

5. **For files, nothing changes for now.** An event beyond the limit ends the read there, and nothing of its block comes out ([0041](0041-nothing-of-a-faulty-block-is-delivered.md)). So a live read that goes over to the files ends too, if it meets such an event there. Whoever raises the limit can start again from the checkpoint, and gets the event. The setting for that comes no later than the first public read of files from storage.

### How much may wait

6. **Each receiver is bounded twice: by a number of events and by a number of bytes.** Whichever is reached first holds the hub back.
   - *Events:* Spruit never asks the hub for more than still fit. So those that it has asked for count already.
   - *Bytes:* those of the messages as the hub sent them, a message that is only partly there included.
   - *Until when:* until the program has taken the event, or in a group, until the merge has. From then on, the group's own budget counts it.
   - In memory, an event can take more than its bytes. The limit of point 1 bounds how much more.
7. **Both bounds are settings of a hub, and hold for each of its partitions.** Their defaults come from measurements with a slow program, when the receiver is built.
8. **There is no bound over all partitions together.** The most that can wait is the sum. The documentation says how to work it out. A group's budget for reading ahead stays as it is ([MERGE](../../spec/merge.md)).

### A message that is too large

9. **The largest message is a setting of a hub too. By default it is 2 MiB:** twice what Standard and Premium allow, since the hub adds annotations of its own. The bound in bytes of point 6 can't be set lower than this: Spruit refuses such settings. If a large message doesn't fit beside those that wait, the rest of it comes once the program has taken enough of them. So every message within the limit can arrive. Beyond this bound, the receiver has room for at least one more piece of a message, an AMQP frame. Otherwise a message that is too large would stop halfway, and nobody would notice.
10. **If a message is larger, the read ends with an error** (0110, point 7). The events before it come first. The error names the limit, its value, and the last event that was given out. Spruit doesn't try again. If Spruit meets such a message only in a check that it makes by choice, the check has failed, and the read goes on (0110, point 10). It can't promise to know the message's number, time and offset without holding all of it, so there is no gap item.
11. **The program can go on in three ways:** raise the limit and start again from its checkpoint, which loses nothing as long as the hub or the files still have the events; read this stretch from Capture's files, if they hold it; or start at a later time, and lose what lies between.

## Consequences

- **One message with very many properties no longer stops every reader of the partition.** But a program that lets every gap pass loses an event that a higher limit would have given.
- **On a hub that takes messages of more than 2 MiB, a program has to raise the limit.** Otherwise the first such message ends the read, and every restart that meets it.
- **More partitions need more memory.** Whoever reads many of them in one process has to look at the sum.
- **Tests need no fault for most of this.** Messages that are too large or have too many properties come from the simulated hub, since a layer for faults never makes up an event ([0118](0118-where-faults-enter-and-what-an-incident-is.md), point 3). A slow program is just a slow test. A message that is cut off in the middle is a fault at the receiver, which 0118 has already: the half message is dropped, no longer counts, and comes again after the reopening.
- **The specification follows,** with shared cases.

**Not settled here:**

- **The defaults of point 7.**
- **How Spruit notices that a message is too large** before all of it has arrived. That is tried when the receiver is built.
- **All names.**

## Alternatives considered

**Too many properties:**

- **End the read.** Nothing is lost without a decision of the program's. But anybody who may send can stop every reader of the partition, again after each restart.
- **Give the event without the rest.** The program gets half an event, and which half depends on the order in which it was sent.
- **No limit on the number for a live message,** since its bytes are limited. No event is refused. But one message of 1 MiB can take about 34 MB in .NET, by calculation, and one of 20 MiB twenty times as much. And the same event would still be refused in a file.
- **A reason of its own for the gap.** A program could tell a limit from broken bytes. But it would be one more public name, for something that the log says.

**An annotation whose value is null:**

- **Let it count toward the limit.** But then the same event can be within the limit in a file and beyond it on the hub, since a file has no nulls.
- **Let it count only if its key comes more than once.** But Spruit would have to compare all keys first, and the rule is hard to explain.

**Files:**

- **The same gap item for files.** One event could then stop nobody there either. But today a passed limit holds back the whole block, and five records say so in one way or another. All of them would change, and both decoders, for an event that nobody has seen. It can still come later.

**How much may wait:**

- **By events alone,** as in Microsoft's client, whose default is [300](https://learn.microsoft.com/dotnet/api/azure.messaging.eventhubs.primitives.eventprocessoroptions.prefetchcount). With events of 1 MB, that is 300 MB for each partition.
- **By bytes alone.** Very many tiny events could wait, and each takes more memory than its bytes. The hub also has to be asked for a number of events.
- **One more bound for all partitions together.** The most memory would be known at once. But a slow partition could take the room that others need, unless a part is kept for each.

**A message that is too large:**

- **A default of 20 MB and some room.** It fits every hub. But then 20 MB could wait for each partition, also on hubs that never have such messages.
- **Room that grows for one large message and shrinks again,** up to 20 MB and a little more. It fits every hub, and takes much memory only while such a message is there. But we don't know yet whether both AMQP libraries allow it. It can come later without breaking a program.
