# 0095. A silent partition can hide that another one has failed

> *Under* wait, *one silent partition holds the whole group. If another partition fails meanwhile, the program may not hear of it from the stream for as long as that lasts. The wait itself loses no event. The failed partition's own telemetry reports the failure as soon as its reader knows it. The record also mends the order of the last items before an error, and brings two sentences of older records up to date.*

- **Status:** Superseded in part by [0103](0103-more-exact-rules-for-merging-partitions.md)
- **Date:** 2026-12-25
- **Deciders:** Peter Shrosbree
- **Supersedes in part:** [0032](0032-how-a-merged-stream-ends.md), point 1, when the ending begins and what it yields first, and its consequence that the error waits for nothing but the consumer; and [0033](0033-a-group-that-carries-on.md) (point 5), which event of a checkpoint the gap item names
- **Issue:** none; it relates to [#31](https://github.com/pcshrosbree/spruit/issues/31)

## Context

Decision 0032 says how a merged stream ends when a partition fails, and that "the error waits for nothing but the consumer". A check of the merge rules by a small model showed that this is not so under *wait*, the policy by which a group waits for a quiet partition without limit.

*For example,* A and B are merged. B is silent: it gives no event, and no watermark that would let A's events through. So the merge cannot release them, since B could still give an earlier one. It takes more of A's items until its memory is full. A's reader has another event ready, which the merge has not taken. Then the reader loses its connection for good, and A's stream ends with an error. That error stands behind the event that is ready. While B is silent, the merge does not take that event, so it does not receive the error. The program waits for B, and does not learn that A is dead.

The same check found a place where the specification could be read in the wrong order, and sentences of older records that later ones have overtaken.

No merge is written yet.

## Decision

1. **An error ends the merged stream when the merge receives it,** as [MERGE-17](../../spec/merge.md#items-of-the-merged-stream) says. Under *wait*, while a silent partition holds the group and the memory is full, the merge need not ask a partition of which it holds an event for anything more, not even for its end. So that can take for ever. The sentence in decision 0032 holds only for an error that the merge has received.
2. **The documentation of *wait* says so plainly,** and names the two ways to deal with it:
   - Each partition's reader reports its own failure in its telemetry as soon as it knows it (0032, point 5).
   - A group that carries on after a set time does not stand still like this, as long as the program keeps asking: it passes over the silent partition, and releases events of the others (0033, point 4). That frees memory, and the merge can come to the error. How long that takes has no fixed bound, since the set time limits how long the stream stands still, and not how long one item waits. A program that has to hear of every failure watches the telemetry.
3. **When the merge receives a partition's error, the mode changes and gap items that are due come first,** before any event that may still be released, and each partition's in their own order. Such an item is due if the merge has received it, has not yielded it yet, and holds no event of the same partition from before it. Otherwise an event could overtake a gap item of its own partition, which [invariant 7](../design/invariants.md) forbids. There is one exception: if the merge has begun to give out the gap items of a stall, it first finishes that step with the event that belongs to it, as MERGE-20 says already. Decision 0032 and the specification named these items only in the third step.
4. **The gap item for a partition that has been passed over** gives as *last known* the last event released from it in this run. If there is none, it gives the event of the checkpoint, but only if the program has had that event. Otherwise it gives nothing. Decision 0033 is older than checkpoints that hold a start or an event still to come ([decision 0066](0066-a-checkpoint-can-hold-a-start.md)). MERGE-20 says it already.

**One question that decisions [0026](0026-merge-time-is-a-running-maximum.md) and 0032 left open has been answered by decision 0066:** a partition for which no checkpoint is stored begins at the start that the program gives.

## Consequences

- **The wait itself loses no event.** No checkpoint passes an event that is still held. So the next run can read it again, if it is still there. The exception is the old one: a start that is made again can move past it (0066).
- **What comes out in the end depends on the silent partition.** Once it has got far enough, the merge takes more of the failed one's items, and at some point its error. Then it releases what the rules still allow, and gives up the rest.
- **The price is time.** A program that looks only at its loop can wait for hours before it learns that A has failed. While B is silent, though, the group stands still in any case, whether A is healthy or not.
- **It matters most for the live reader.** In a read of files, a request that fails for a part fetched ahead is no error until the reader needs that part ([decision 0085](0085-how-long-spruit-waits-for-storage.md), point 5), and behind a full memory it mostly does not need it yet.
- **The specification changes** in MERGE-10, MERGE-15 and MERGE-17, and in the form of the shared cases. Five shared cases are new, and [the page on groups](../design/groups-and-merge.md#stall-policy) says what *wait* can hide.

**Not settled here:**

- **Whether an error may overtake the items of its own partition.** It would then reach the program although the memory is full. But a gap item or a mode change that the merge has not taken would never reach the program in that run. And each partition would need a second way to the merge, beside its items. That belongs to the design of the live reader, and so does the question whether it could still be added after the first release.
- **What the watermark of the group is if no source counts any more,** such as when one is passed over, and all others have ended normally and hold no event. It has no effect until merged streams yield watermarks ([#31](https://github.com/pcshrosbree/spruit/issues/31)).

## Alternatives considered

- **To let an error pass a full memory only if it is the source's next item.** The merge would have to know that an error comes next without taking a batch. And if only one event stands before the error, it does not help, and the program waits as before.
- **To leave the sentence as it is.** Somebody would build on it, and the failure would show only in production.
