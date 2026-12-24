# 0064. A read can end when it has caught up

> *A read of files only can be given an end. The reader lists the files once when it starts, delivers what they hold, and then ends normally. So a job that fills a table again can finish by itself. Silence never ends a read. For a read that uses the live hub, such an end comes later, once it is settled how the reader learns the hub's newest event.*

- **Status:** Accepted
- **Date:** 2026-12-24
- **Deciders:** Peter Shrosbree
- **Supersedes in part:** for a read of files only that has an end, every rule of decisions [0053](0053-which-source-a-read-uses.md) (points 9, 11 and 13) and [0055](0055-where-a-read-can-start.md) (points 7 and 9) that makes the reader wait for a later file
- **Issue:** [#144](https://github.com/pcshrosbree/spruit/issues/144), for a read of files only

## Context

A partition's stream ends only with an error, or when the program cancels it ([ITEM-21](../../spec/stream-items.md#what-is-not-an-item)). Some jobs read what is there and finish. Such a job cannot always tell when it has everything:

- **No event for a while proves nothing.** The reader may be slow, or a connection may be down ([decision 0056](0056-a-wait-limit-and-how-far-behind-a-read-is.md)).
- **An event after the wanted time proves nothing either.** Enqueued times can go backwards.
- **In a group, one quiet partition holds the others back** under the *wait* policy. An unused partition does so for ever ([MERGE-13](../../spec/merge.md#release)).

For files, there is something definite: a list of them, once it is complete.

## Decision

### The end

1. **A read can be given an end, "caught up".** It is an option of the read, with no end as the default. The sketch calls it `End.CaughtUp` in .NET and `End::CaughtUp` in Rust.
2. **For now, only a read of files only can have it.** In a group, that has to hold for the hub of every partition. Otherwise the read fails with an error at once, before it reads anything.
3. **The reader lists each partition's files once, when the read starts. For this read, that list is the archive.** Starts, checkpoints and all checks go by the files in it, as in every read of files only. A file that is not in the list is not part of the read.
4. **Where a rule makes the reader wait for a later file or list again, this read ends normally instead:** without an error, and without an item that says so. In a run, the assignment says that its read has caught up ([decision 0058](0058-a-run-and-how-it-saves-stops-and-fails.md), point 15).
5. **Nothing else ends the read normally:** no silence, no time-out and no answer from the hub.

### What follows for starts, gaps and errors

6. **A read can end normally without an event.** That is so if the start selects nothing in the list: a start at the newest event, a time or a number that lies ahead, a partition without files, or a checkpoint that the files have not reached. None of these is an error or a gap by itself. An event that the start does select is delivered, even if it is the last one in the list, such as the event of a checkpoint *at* an event ([decision 0066](0066-a-checkpoint-can-hold-a-start.md)). An offset that is not found stays an error.
7. **Gaps and errors follow the rules for every read.** Where these let the reader go on after a file that it cannot read, and no later one in the list can be read either, the gap item has no *next found*, and the read then ends normally. Where they end the read with an error, it ends with that error. A file of the list that has gone or changed by the time the reader needs it counts as one that cannot be read.
8. **A list that the reader could not get in full is an error,** also if it does not come to an end within a set limit. A part of a list never counts as the archive.
9. **This read never reports that Capture has stalled,** since it waits for nothing. The rule for an event that the hub has named (`known-event-missing`, ITEM-18) stays as it is.

### A group

10. **Each partition has its own end.** The merged stream ends normally when all of them have ended and everything they gave has been released. That includes a partition that the group has passed over.
11. **A partition that has ended normally, and of which no event is waiting, no longer holds the others back.** It has no more events in this read. One that has failed may still have had an earlier event to give ([decision 0032](0032-how-a-merged-stream-ends.md)).
12. **While the program asks for an item, a partition of which no event is waiting can always give its next item or its end,** however much the merge has read ahead from the others. Otherwise a full buffer could hide the end that would free it. That holds under both stall policies.

### Checkpoints and runs

13. **The checkpoint is the ordinary one.** A later read makes a list of its own, and goes on from the checkpoint by the ordinary rules. So a job each night can take what is new. The end changes nothing about what a checkpoint can hold (decision 0066).
14. **An assignment is finished when** its read has given the caught-up end, and every call of the program's handler or loop has returned without an error. If the run keeps progress, every save that decisions 0058 and 0066 ask for, or that the loop has begun, also has to be stored. The end causes no save of its own. A loop that returns after it has received this end does not ask for a stop. One that returns before that does, as in decision 0058, point 16. When all its assignments are finished, the run ends normally, unless that record's rules on failures and stops say otherwise.
15. **Together with a coordinator, this end is refused for now.** What a finished assignment means to the other owners belongs to the design of the coordinator ([#31](https://github.com/pcshrosbree/spruit/issues/31)).

## Consequences

- **"Caught up" means the list, and not the hub.** Events that Capture has not written yet are missing: those of the last window, and more if Capture is late or has stalled. The documentation says so where it explains the end.
- **The list is no picture of one moment.** A long one comes in [pages](https://learn.microsoft.com/rest/api/storageservices/list-blobs), and Microsoft does not promise that they all show the same moment. So a file that comes or goes meanwhile may be in it or not. Each partition of a group has a list of its own, too.
- **There is no sharp cut at a time.** A program can keep only the events of one day. But Capture may still write more events of that day later.
- **A file that turns up behind the checkpoint is not read,** if it comes late and holds events from before it. That is so for every read that resumes.
- **A group's order can differ between two reads with an end and one long read.** The first releases P's event of 10:20 because Q has ended at 10:10. Q's event of 10:15 comes in a later file, and the second read gives it. Decision 0066 promises the same order after a restart; that holds as long as no partition ended normally in between. Under *wait*, the same valid streams of the partitions, all with a normal end and from the same checkpoints, always give the same events in the same order.
- **A group with an unused partition can finish.** Without an end, such a group releases nothing under *wait*.
- **A request that is waiting can get the normal end as its answer.** That adds to decision 0056, and to what decisions 0039 and 0049 say about how a partition's stream ends.
- **The specification changes:** ITEM-19, ITEM-21, MERGE-11 to MERGE-13, MERGE-15, MERGE-17, MERGE-20 and the canonical form, where a normal end gets a line of its own.

**Not settled here:**

- **An end for a read that uses the live hub.** Its end would be the hub's newest event at the start. How the reader learns that is open ([#12](https://github.com/pcshrosbree/spruit/issues/12)).
- **A read of files with no hub to name** ([#112](https://github.com/pcshrosbree/spruit/issues/112)).
- **Which failures end a read,** and which it goes on after, for this read as for every other ([#27](https://github.com/pcshrosbree/spruit/issues/27)).
- **The limit for the list** ([#28](https://github.com/pcshrosbree/spruit/issues/28)).
- **All names.**

## Alternatives considered

- **An end at a time.** Jobs do ask for it. But enqueued times can go backwards, so an event of yesterday can come after one of today, and a quiet partition may never show that the time has passed. A program can take the events that it wants from a read that ends when it has caught up.
- **An end at a sequence number.** It means something else in each partition. A program that knows the number can stop its loop there.
- **Stop after a silence.** It is simple. But it stops too early when something is slow, and nobody hears of it.
- **An item "caught up", and the read goes on.** That serves a program that wants to go on live. But a job that wants to finish would still have to stop by itself, and the item would have to be defined for a hub first.
- **List again and again** until no new file comes. Then the read ends later, but no more surely, and on a busy partition perhaps never.

## References

- [Decision 0055](0055-where-a-read-can-start.md): what each start means.
- [Decision 0039](0039-a-capture-file-in-memory-and-no-channels-in-the-api.md): the read of one file in memory ends when the file does. That does not change.
