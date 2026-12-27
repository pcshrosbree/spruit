# 0066. A checkpoint can hold a start

> *For a partition that has not given any event yet, a checkpoint holds where the read of it began: after a named event, at a named event, or simply a start to make again. A restart looks for the event that is named, and reports it if that is gone. A run can therefore keep its progress for a merged group of several partitions, and for a start at the newest event. Both were refused until now.*

- **Status:** Superseded in part by [0076](0076-a-resume-when-the-checkpoints-file-cannot-be-read.md), [0098](0098-when-only-the-offset-differs.md) and [0110](0110-when-a-live-reads-connection-to-the-hub-breaks.md)
- **Date:** 2026-12-24
- **Deciders:** Peter Shrosbree
- **Supersedes in part:** points 3 and 4 of [decision 0058](0058-a-run-and-how-it-saves-stops-and-fails.md): when a plan's first start counts, and two plans that it refuses
- **Issue:** [#31](https://github.com/pcshrosbree/spruit/issues/31), its question on a partition with no committed position

## Context

A checkpoint holds, for each partition, the last event that the program was given ([decision 0017](0017-checkpoints-per-partition-committed-per-group.md)). A partition that has given nothing yet has no such event. Then the checkpoint cannot say where a restart goes on. That hurts in two cases, and decision 0058 refuses both where a run keeps its progress:

- **A group of several partitions.** The merge can release events of P before it has released any of Q. The program saves its place, and the process ends. The checkpoint has a place for P and none for Q.
- **A first start at the newest event.** The process ends before the first event has come. The next run starts at an end that has moved on, and the events in between are missed without a word.

**To begin at the first start again is not enough.** Suppose that Q's read began at the earliest event, and the reader had found number 10 and not delivered it yet. While the program is down, the hub removes 10. The next run begins with 11, and nobody hears of 10. If the files still hold an older event, 10 even looks like an ordinary hole in the numbers.

## Decision

### What a checkpoint holds

1. **For each partition, a checkpoint has one entry.** It is one of these:

   | Entry | When | On a restart |
   | --- | --- | --- |
   | *After* an event | The program was given this event last. Or it has been given none, and the read began right after this event: at the newest event, or after an offset | The reader looks for this event, and goes on after it |
   | *At* an event | The program has been given none, and the read began in another way. This is the first event, which the reader has found, with no gap item before it | The reader looks for this event, and gives it first |
   | A start to make again | The reader has not found the event for one of the two entries above, or a gap item stands before it (point 6). It is the start as it was given, or the earliest event in two cases of point 4 | The start is made |

2. **An event in an entry is known by its sequence number, offset and enqueued time.** So the reader checks it as it checks every checkpoint ([decision 0029](0029-positions-are-opaque-and-both-seam-checks-compare-three-fields.md)). What follows if the event is missing, if the files have not come that far yet, or if another event has its number ([decision 0062](0062-another-event-under-the-same-number.md)), is as for every checkpoint.
   **A restart *at* an event differs in one thing: the program has not had that event yet.** So if the reader finds it, the program gets it first. Until the first delivery, no gap item has a *last known*, since the event itself is among those that may be lost. That holds too for a stall that a read of files only reports (decision [0053](0053-which-source-a-read-uses.md), point 11), and for another event under the same number (decision 0062, point 6), even if one source holds the right one. What decisions 0053 (point 7) and [0055](0055-where-a-read-can-start.md) (point 1) say about a checkpoint's event, that it is not given again, holds for an entry *after* an event.
3. **Only an event that was delivered has a merge time in its entry.** As long as a partition has given no event, its entry gives nothing to the running maximum, not even an enqueued time. The maximum begins with the first event, as in a run without a break. Point 4 of [decision 0026](0026-merge-time-is-a-running-maximum.md) is about older checkpoints of delivered events.
4. **A start at the newest event needs the event at the end,** with those three fields. It is the end that decision 0055 means: the hub's, or for a read of files only, that of the files. The entry is a start at the earliest event instead if the partition has never held an event, or for files only, if the files hold none. In every other case without such an event, a run that keeps progress cannot begin, and fails. An ordinary read begins, and offers no checkpoint until it has an entry for every partition. The last event in the files is no replacement for the hub's end, since the hub may have gone further.

### When an entry changes

5. **An entry that names an event stays until the merged stream releases an event of its partition.** That holds in later runs too, so it is never replaced by a start.
6. **A start to make again becomes one of the other two entries as soon as the reader has found the event for it,** in the first run or in a later one, even while the merge still holds the event. There is one exception: if a gap item of the partition's own stream stands before that event, the start stays in every checkpoint until the event is released. The next run then checks that stretch again.
7. **The entries of an assignment are committed together,** as before. An ordinary read gives them too: the checkpoint of a merged batch has an entry for every partition of the group, with the one exception in point 4. A program that keeps its own progress can also get a checkpoint before the first batch.

### What a run does with it

8. **A run looks up each partition by itself.** If the store has an entry for it, that counts, and not the plan's first start. That holds too if the partition has moved from another group, or was taken out and put back, or if somebody has changed the plan. The plan's first start is only for a partition for which the store answers that it has no entry.
9. **If a run keeps progress, and a partition of an assignment has no entry, the run saves a first checkpoint for that assignment as soon as it knows the starts,** without waiting for an event. Before that save is confirmed, the program is given nothing from that assignment, and its function for gaps is not called for it. That save has the outcomes of every other one (decision 0058, points 7 to 10).

**The two plans that decision 0058 refuses in its point 4 are allowed with this record.** In its point 3, "holds no checkpoint" now means: no entry for this partition.

## Consequences

- **A restart that reads the same events gives them the same merge times and the same order** as a run without a break. As before, a group that carries on through a stall can give another order.
- **To begin elsewhere, a program has to remove its checkpoint,** or use another store. A changed first start alone does nothing for partitions that the store knows. The documentation of a plan says so.
- **Before the first checkpoint is stored, nothing holds the start.** If the process ends before that, the next run makes a new first start for each partition without an entry. At the newest event, that can miss what came in between. If the save was stored and only its answer was lost, the next run goes on from what is stored.
- **A start to make again can still move,** as long as the stored checkpoint has it. That is so if the reader had found no event, if a gap stood before it, or if the process ended before the next save. That is so too if the read began at the newest event of a partition that had never held one: the entry is then a start at the earliest (point 4). The earliest event can later be another one, without a gap item. With a time, events can be passed by as well, since enqueued times can go backwards.
- **A quiet partition can give a gap item with nothing lost,** if the event in its entry has expired in the hub and is in no file. That is so for every checkpoint.
- **There is one more save at the first start,** and if the store gives up on it, the run fails before the program has handled anything from that assignment.
- **A partition that joins a group** can bring events that are older than what the group has released before.
- **The specification changes:** EVENT-18, ITEM-16, ITEM-18, ITEM-19, MERGE-4, MERGE-20, and the terms of the merge rules. The shared cases come with [#19](https://github.com/pcshrosbree/spruit/issues/19).

**Not settled here:**

- **How the reader learns of the last event** for a start at the newest one. Microsoft's clients show that the service names it with [number, offset and time](https://learn.microsoft.com/dotnet/api/azure.messaging.eventhubs.partitionproperties). How Spruit asks, and what the answer is when every event has expired, stays open. If a quiet partition's end cannot be learned, a run that keeps progress cannot start there at the newest event ([#12](https://github.com/pcshrosbree/spruit/issues/12)).
- **The stored form of a checkpoint,** and all names ([#31](https://github.com/pcshrosbree/spruit/issues/31)).
- **A checkpoint of the Event Processor,** which has no enqueued times and names only partitions that have given an event ([#31](https://github.com/pcshrosbree/spruit/issues/31)).

## Alternatives considered

- **Make the plan's first start again.** It needs no change to the checkpoint. But it can miss events without a word, as the context shows, and it moves if somebody changes the plan.
- **Save a sequence number only,** and start there. It is shorter. But a number that is gone cannot be told from a hole ([invariant 3](../design/invariants.md)), and another event under the same number would not be noticed.
- **Wait with the first save until every partition has given an event.** One quiet partition would then keep the whole group from saving.
- **Keep refusing the two plans.** Merged groups are a main reason for Spruit, and a service that wants only new events is an ordinary one.

## References

- [Decision 0055](0055-where-a-read-can-start.md): what each start means. Its point 11 already says that the first event found stays the first.
- [Coordination and checkpoints](../design/coordination.md#checkpoints): what a checkpoint holds.
