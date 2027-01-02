# 0097. Capture's files can hold two histories of a partition

> *If a hub is deleted and made again under the same name, a partition's numbers can begin again, and Capture's files can then hold two histories side by side. A read of files only that goes on from a checkpoint could miss that and say nothing. From now on it also looks at the time when it does not find the checkpoint's event, and ends with an error if the files seem to hold another history.
> It can still miss some new beginnings. And a clock that went back by more than ten seconds can cause the error although nothing is wrong.*

- **Status:** Superseded in part by [0098](0098-when-only-the-offset-differs.md), [0134](0134-asking-again-before-spruit-says-that-an-event-is-missing.md), [0141](0141-a-gap-item-at-a-start-comes-before-a-lack-of-memory.md) and [0200](0200-which-error-ends-a-read-when-several-wait.md)
- **Date:** 2026-12-26
- **Deciders:** Peter Shrosbree
- **Supersedes in part,** for a resume that reads files only: [0053](0053-which-source-a-read-uses.md) (point 13, that such a read waits while the files have not reached the checkpoint's event, and goes on after a gap item if they have passed it); [0062](0062-another-event-under-the-same-number.md) (that the read ends whenever a file holds another event under the checkpoint's number, and that `position-mismatch` is only for two events with one number); [0070](0070-a-file-that-cannot-be-read-ends-the-read.md) (point 10, that a later file with the checkpoint's number or a lower one is enough to rule out the earlier files); and [0076](0076-a-resume-when-the-checkpoints-file-cannot-be-read.md) (points 1 to 5, 8 and 10: what the next event is, and what follows if the files show another history). For every read of files only, also 0070 (point 9, on the number for a new start)
- **Issue:** [#18](https://github.com/pcshrosbree/spruit/issues/18), one part

## Context

Sequence numbers rise within a partition. That holds for one *history* of the partition. Microsoft says that deleting a hub [also removes all associated state](https://learn.microsoft.com/rest/api/eventhub/delete-event-hub), and in one of our runs a new hub's first events had [the numbers from 0 on](../../spikes/results/data-lake-run.md). So the numbers can begin again if a hub is deleted and made again under the same name. We have not tried that. If Capture then writes to the same place as before, the files of both histories lie side by side.

*For example,* the first file has events 1 to 6 of the old history. The events of the new one came ten minutes later: 0 to 3 in the second file, 4 and 5 in the third. A read goes on after old event 6.

Until now, the reader looked for a checkpoint's event from the last file that begins with its number or a lower one. In the example that is the third file. It never looked into the first one, found nothing, and took the files for being behind. Reads set to end when they caught up ended normally. Other reads waited. Neither kind of read reported the six new events. If the new history had no event 6 and went on with 7, the read went on there, and nothing reported the events before it.

## Decision

This is for a read of files only. *C* is the checkpoint's event, and a *resume* is a read that goes on from a checkpoint. [ITEM-19](../../spec/stream-items.md#starts-and-resumes) has the rules step by step.

1. **The reader first looks where it did before:** in the last file that begins with C's number or a lower one. If it comes to C there before a number that does not rise, the read goes on from C as before. If not, nothing in that file counts yet.
2. **If this look does not find C, the time counts too.** The reader now searches from the last file whose first event has C's number or a lower one, and is not later in time than C. If that event's time cannot be used, its number alone decides. If there is no such file, the reader searches from the first one. The search ends at C, at another event with C's number, or at the first greater number. It also stops if a number does not rise inside a file. Otherwise it goes on to the end of the last file. If it comes to C, nothing that it met before counts.
3. **If the search finds neither C nor another event with its number, an event with a lower number and a time more than ten seconds after C's shows another history.** Its offset has to be usable too, since the error names it. The stream then has a gap item with the reason `position-mismatch`, and ends with the error of that name. The error gives C and the first such event.
   - **This widens what `position-mismatch` means.** Until now, it was only for two events with the same number.
   - **It counts before the exception for the next number.** So the read ends even if the files go on with the number right after C's. The reader does not ask the hub either, and the program's choice to go past files that cannot be read plays no part.
   - **Some faults come first,** since a new read or a person can help there: a file that could hold C and has changed or gone since it was listed, or has another fault that ends every resume (decision 0076, point 9), and a number that does not rise inside a file.
   - **Another event with C's number** is a `position-mismatch` as before, and the error names that one, even if the search has met a lower number too.
4. **If the numbers begin again from one file to the next, the error says where.** That is so if a file's first event has a number that is not greater than the one before it, a usable offset, and any later time. The read ends there, as before, with the error for a number that does not rise. But that error now names the first number of that very file for a new start, and not one behind the file. It can be a number that the program has had, with another event. A new read that starts there goes by point 6.
5. **When the reader notices another history, it stops.** The program chooses where to start again.
6. **A start at a sequence number goes by the numbers alone, as before.** If a file of the later history begins with that number or a lower one, the read does not look at the earlier history, and says nothing of it. A start at a time T takes the first event, in the order of the files, whose time is T or later.
7. **[Invariant 3](../design/invariants.md) now says that numbers rise within one history of a partition.** Between two histories, a greater number does not mean a later event. One read still gives rising numbers only, since it ends where they fall.

**The ten seconds in point 3 are a number that we chose.** They are there because a hub's clock can be set back a little while Capture has not written C yet. Without them, any such step could end a sound read. In [one run](../../spikes/results/geo-replication-run.md), five of Capture's files began with a number below the last one of the file before, and the first event of each was at least 64 seconds later than that last one. So ten seconds would have been short enough there. We have no measurement of a clock that went back. The number can be changed when we know more.

## Consequences

- **In the example, the read now ends with an error that names 0 for a new start.** If the first file has been deleted, the read ends with the other error. That one names event 6 and event 0, and no new start.
- **A program that starts again at the number in the error can get numbers that it has had before, with other events.** One that drops numbers it has seen would lose them.
- **A sound read can end with `position-mismatch`.** It takes two things together:
  - The hub's clock went back, so that the search meets an event before C whose time is more than ten seconds after C's.
  - The reader cannot find C: Capture has not written it yet, or its file was deleted, is damaged or is in the archive tier.

  Before this record, such a read could go on rightly: after event 6, whose file was deleted, with event 7. The program can then start at a sequence number or a time of its own choice.
- **A small step back of the clock can matter too, if a file cannot be read.** Before, a later file that begins with a lower number than C's ruled out that file. Now it does so only if its first event is not later than C. So a read that went on with a gap item can end with the error of a file in the archive tier.
- **Some new beginnings still go unnoticed.** A read can then go from one history to the other and say nothing. For example:
  - The times of the two histories differ too little. If a file of the new history begins with C's number or a lower one, and no later than C, the reader does not look at the files before it. And if the search does not find C, only an event with a lower number and a time more than ten seconds after C's shows another history.
  - New events pass C's number within those ten seconds, none of them has that number, and C's file is gone. If the next one has the number right after C's and is the first in its file, a read after C goes on there.
  - The files with the new history's first events are gone. The step from old event 6 to new event 7 looks sound.
  - The search ends at a number greater than C's before it comes to an event that would show the other history.
  - Two events agree in number, offset and time. The reader takes them for one.
  - C is an event of the new history, and its file is gone. If an old event has the next number and is the first in its file, it comes out as if it came next.
- **If the first look finds C, there is no second search.** Otherwise the search can take in every file. In one history whose times do not go back, it begins where the first look did.
- **For the error, the reader keeps one more event's number, offset and time.** That does not grow with the number of files.

**Not settled here:**

- **A read that also uses the hub.** Which source it trusts when the files show another history is for the design of the live reader.
- **A forced promotion in geo-replication** ([#15](https://github.com/pcshrosbree/spruit/issues/15)). In one run, a forced promotion left two histories in Capture's files ([the results](../../spikes/results/geo-replication-run.md)). The rules look only at numbers, times and offsets, whatever the cause is.
- **Files whose order is not that of the histories,** so that events of the old one lie behind those of the new one.

## Alternatives considered

- **Search every earlier file until C is found.** If the file with C has been deleted, that alone would still not show another history. If the files are only behind, each start would read all of them.
- **Compare the file where the search begins with the one before it.** In the example both are of the new history, so nothing would show. A sound start at a time in the new history would become an error.
- **Go by the time from the beginning.** If the clock went back within the new history, the reader could pass over the file with C, and report an old event with the same number instead.
- **Take any lower number with a later time for another history,** without the ten seconds. A small step back of the clock could then end a sound read whenever the files are behind.
- **Leave it, and name it as a known limitation.** The loss would stay silent, and [invariant 7](../design/invariants.md) says that gaps never are.

## References

- [Decision 0071](0071-a-step-between-two-files-is-a-possible-gap.md): the step from one file to the next, and what it cannot show.
- [Decision 0076](0076-a-resume-when-the-checkpoints-file-cannot-be-read.md), point 9, and [decision 0079](0079-which-files-stay-settled-at-a-restart.md), points 4 and 5: which fault gives the error. That stays as it is.
- [ITEM-18, ITEM-19 and ITEM-22](../../spec/stream-items.md#gap-items): the rules in full.
