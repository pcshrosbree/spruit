# 0182. A damaged event where a read of files and hub begins

> *Before a read gives its first event, it can meet one that is damaged. If that is the files' first event, the read ends with its error. If the hub's event shows that the files and the hub hold two histories, the read says so, although one field of it can't be used. In each case the program hears at once what is wrong.*

- **Status:** Superseded in part by [0200](0200-which-error-ends-a-read-when-several-wait.md) and [0201](0201-when-a-file-does-not-answer-at-a-start-at-a-number.md)
- **Date:** 2026-12-31
- **Deciders:** Peter Shrosbree, by delegation
- **Supersedes in part:**
  - [0054](0054-a-chosen-switch-needs-the-position-in-both-sources.md) (point 7) and [0055](0055-where-a-read-can-start.md) (point 1): that a read begins with the first fitting event that either source holds, also if the files' one is damaged
  - [0164](0164-a-start-at-a-number-in-the-files-and-the-hub.md) (point 2) and [0165](0165-events-that-are-gone-at-a-start-at-a-time.md) (point 3): that the reader asks the hub how far it goes before the read begins, also if the files' first event is damaged
  - [0070](0070-a-file-that-cannot-be-read-ends-the-read.md) (point 6): that a mismatch is only found if both events have an offset that can be used
  - [0062](0062-another-event-under-the-same-number.md) (point 10): that the error for two events always gives the offset of each
  - [0119](0119-a-start-at-an-offset-can-carry-the-number.md) (point 2) and 0055 (point 10): that the reader always looks in the files if the hub's first event isn't the one
  - [0161](0161-a-second-question-to-the-hub-at-a-start-at-a-number.md) (point 2) and [0180](0180-what-settles-a-look-at-the-newest-event.md) (point 3): that the read ends with the error for the offset if the hub's newest event has become another one, and the offset of that one can't be used
  - [0191](0191-more-events-are-remembered.md) (points 2 and 5): that a read which can begin in the hub remembers the files' first event, and brings no error for it, also if that event is damaged
- **Adds to:** 0070 (points 1 and 10) and [0184](0184-an-offset-that-the-hub-cannot-be-asked-for.md), which leaves the case of point 4 open
- **Issue:** [#40](https://github.com/pcshrosbree/spruit/issues/40)

## Context

*A damaged event* has a sequence number that can be used, but its enqueued time or its offset can't be. *F* is the first event in the files that fits the start. We know of no real event like that.

**The files' first event can be damaged.** *For example,* Capture was switched on yesterday, and the hub keeps events for seven days. The hub holds 1 to 900, and the files begin with 500. The offset of 500 can't be used there. A program starts at the number 100. By 0054 and 0055, the read would begin in the hub. By 0070, a file that can't be used ends the search for a start.

**The hub's event can be.** *For example,* the files begin with 500, enqueued at 10:00. The hub's first event has the number 500 too, but was enqueued at 14:00, and its offset can't be used. Another time under one number shows two histories, as when a hub was deleted and made again. By 0062, the error names each event by its number, offset and time, and here one offset is missing.

**At a start at an offset, the hub's first event can have no usable number.** If its offset is another one, the reader looks in the files by 0055, or by 0119 if the program gave a number too. But it can't remember such an event. If the files lack it, the read would go past it, and nothing would say so.

## Decision

Points 1 and 2 are for a read that uses the files and the hub, at a start at the earliest event, at a sequence number or at a time. Points 3 and 4 are for every read that uses the hub, also the hub alone.

1. **If F is damaged, the read ends at once with the error for that event.** The reader doesn't ask the hub, and needs no answer from it. So it doesn't begin in the hub and remember F, as it does with a sound one (0191). At a start at a time, an event of the files whose time can't be used ends the read too, if it comes before F: nobody can tell whether it fits the start. That is so already (0070, point 10).
2. **If the hub's first event has F's number and another time, the read ends with the error for two histories,** also if the offset of the hub's event can't be used. The gap item with the reason `position-mismatch` comes before the error, as 0062 has it (point 8). If a gap item `start-unavailable` is due as well, that one comes first of all. The error leaves out the offset that can't be used.
   - *If the hub's event says nothing against F, the read begins with F.* That is so if both times are the same and only its offset can't be used. At a start at the earliest event or at a number, it is also so if the time of the hub's event can't be used. At a start at a time, the read ends with the error for that event then, as before: nobody can tell whether it fits the start.
3. **The check of the hub's newest event at a start does as in point 2.** It is the one of 0161 (point 2) and 0180 (point 3), at a start at a number, at the newest event or at a time. If the event under that number has another time, the gap item and the error for another history come, and the error leaves out an offset that can't be used. If its time can't be used, the older rules hold.
4. **At a start at an offset, the read ends with the error for the hub's first event if the number of that event can't be used,** whatever its offset is.

## Consequences

- **A program hears of a damaged F at its first call,** just as of a damaged file that the reader needs to find the start. Nothing is lost without a sign.
- **It can lose events in the end.** In the first example, every new start at 100 ends in the same way, as long as the file stays damaged. Meanwhile, the hub goes on removing events by age. A program can read the hub alone until then, if it leaves the files out of the settings ([0063](0063-a-hub-without-capture.md)).
- **Point 4 can end a read whose event is in the files.** The program can then read the files alone.
- **The error for two histories needs a form in which an offset is missing.**
- **The specification changes with this record,** in ITEM-18, ITEM-19 and ITEM-22, and both libraries with it.

## Alternatives considered

- **For point 1, look in the hub all the same.** The read would get what the hub still has in front of F. But it would have seen a damaged file and not told the program, and a whole damaged file would still end the read in the same place. A way to read on past damaged records is planned. It belongs there, where the program chooses.
- **For points 2 and 3, end with the error for the offset.** The error would name the smaller of the two problems.
- **For point 2, begin with F.** The read would have seen a sign of another history and not told the program.
- **For point 4, look in the files, and give a gap item later** if the read doesn't meet the damaged event in the hub. That keeps 0119. But the item could come long after the start, also if the files had that event.
