# 0164. A start at a number in the files and the hub

> *A read of the files and the hub starts at a sequence number. Two things are new. If the hub had events in front of the files' first one and removes them before it gives any, a gap item says so. And if the hub's newest number stays below one in the files, the two don't fit together, and the read ends with an error.*

- **Status:** Superseded in part by [0162](0162-another-history-at-a-start-or-a-resume.md), [0182](0182-a-damaged-event-where-a-read-of-files-and-hub-begins.md), [0200](0200-which-error-ends-a-read-when-several-wait.md) and [0201](0201-when-a-file-does-not-answer-at-a-start-at-a-number.md)
- **Date:** 2026-12-30
- **Deciders:** Peter Shrosbree, by delegation
- **Supersedes in part:** [0161](0161-a-second-question-to-the-hub-at-a-start-at-a-number.md), its sentence that everything stays as it was if the first event comes from the files; and [0055](0055-where-a-read-can-start.md) (point 9), for the same case
- **Adds to:** [0062](0062-another-event-under-the-same-number.md) (point 8) and [0097](0097-capture-files-can-hold-two-histories.md); and [0163](0163-events-that-the-hub-removes-under-a-live-read.md), whose way of asking again holds here too
- **Issue:** [#40](https://github.com/pcshrosbree/spruit/issues/40)

## Context

**The reader looks in both sources for the first event from the number N on.** Two things can go wrong without a sign.

**The hub can remove events after its answer.** *For example,* a read starts at 10, and the files begin with 20. The hub says that its oldest event is 8, so it still has 10 to 19. Before it gives its first event, it removes all up to 19. The first event is then 20, from the files. By the old answer, 10 was only in a hole, and nobody hears that 10 to 19 are gone. 0161 closed this only for a first event from the hub.

**The hub can have another history than the files,** as when it was deleted and made again, or when a failover lost its newest events. *For example,* the files end with 90, a read starts at 100, and the new hub has only come to 5. The reader would wait at the hub for 100 and pass over 6 to 99 of the new hub. Yet it has both numbers in hand: within one history, Capture can't have written an event that the hub never had.

## Decision

For a read that uses the files and the hub, at a start at the number N, or after N − 1. *F* is the files' first event from N on, if they hold one.

1. **If the files hold the event numbered N, the read begins with it,** and needs nothing from the hub for that.
2. **Otherwise the reader asks the hub how far it goes. An answer whose newest number is below that of an event in the files is none.** That event is the last one that the reader can read in the block of the file that has F, or if the files hold none from N on, their last one. Within one history, Capture can't have written an event that the hub never had. So the answer is old, or the hub has another history. The same holds for an answer that the partition never had an event.
   - *Why the last one of the block:* the reader has the whole block in hand by then. The hub can have been set back into the middle of it, as by a failover, and F alone wouldn't show that.
   - *The reader asks again,* as at a jump (0163, points 3 and 4), until the answer time is over.
   - *If no answer has reached that event by then,* the two don't fit together, and the read ends. First comes a gap item with the reason `position-mismatch` that names neither event, then the error of that name. No other gap item comes.
   - *If the hub's newest event has the number of that event and another time,* the read ends in the same way, at once (0062).
   - *If no answer has come at all,* the read ends with an error that says so.
3. **The error names the event of the files that the reader compares, and the hub's newest one,** with their sources. Its text says that the two don't fit together, and not why. If the partition never had an event at the hub, it says that.
4. **If F has a higher number than N, and the hub's oldest number is that of F or higher, the hub holds nothing in front of F.** Then the files alone decide: `start-unavailable` comes before F if they hold no event below N. It makes no difference from which source F then comes. If the hub's oldest number is just that of F, the reader compares the hub's event with F, as before. If the hub gives none in time, the read begins with F.
5. **If F has a higher number than N, and the hub's oldest number is below that of F, the reader opens the hub at N.**
   - *If the hub gives an event with a lower number than F,* that is the first one, and 0161 holds for it.
   - *If its first event has the number of F or a higher one,* F is the first event of the read. The reader then asks the hub for its oldest number once more, as in 0161 (points 3 and 4). The answer has to reach the event that the hub has given, and the newest number that any earlier answer has named. If it doesn't, the reader asks again, as in point 2. If the oldest number is N or higher, `start-unavailable` comes before F, also if the files hold an event below N. The hub had held something in front of F, and has removed it.
   - *If the hub gives nothing in time,* the read ends with an error that says so. The hub may still hold events in front of F.
6. **If the files hold no event from N on, the start goes on in the hub,** by 0161.
7. **A start at the newest event always begins in the hub,** whatever the files hold.
8. **Every answer of this look shows what the hub had, also one that counts as none** for its question, as at a jump (0163). Of the oldest numbers that they have named, the greatest one counts in points 4 and 5. Point 4 is settled before the reader opens the hub, so the answers to the second question of point 5 don't count there. And if one of them has named a number, as the oldest or the newest, that is N or higher, and lower than that of the read's first event, the hub had an event there, and `start-unavailable` comes too, also if the files hold an event below N. This holds at a start in the hub alone as well (0161).

## Consequences

- **No event from N up to the first one of the read is missing without a sign because the hub has removed it after its first answer,** whichever source the first one comes from. These cases are left:
  - *The files can have a hole around N.* If they hold 3 and then 7, the read starts at 5, and the hub's oldest event is already 7 when the reader looks, nothing says that 5 and 6 may be missing.
  - *The hub's oldest number can lag* behind what it has removed, as 0161 says.
- **An item can come although nothing from N on is missing,** as in 0161: if the files hold 3 and 7, the read starts at 5, and the hub removes 3 and 4 before its first event.
- **If the hub was made again, the program doesn't get the old events of the files in such a read.** A read of files only still gives them.
- **A sound read can end with this error** if all answers in the answer time lag behind what Capture has written. With little traffic, we have seen no answer that lags. Soon after a forced promotion, answers were late ([geo-replication run](../../spikes/results/geo-replication-run.md#what-a-reader-sees-of-a-promotion)).
- **A sound read can also end with an error if the hub removes everything, F included, between its answer and its first event.** Then it gives nothing in time (point 5).
- **If the new hub has already come as far as the files, the numbers show nothing.** The same is so if the files hold the event N. Then only the check at the end of the files can find out.
- **The specification changes with this record,** in ITEM-18, ITEM-19 and ITEM-22. Four shared cases show point 2. No shared case can show point 5, since no step changes the hub between its answer and its first event.

## Alternatives considered

- **Begin with what the files have, and look at the hub at their end.** The program would get the old events first. But then the read ends there with an error about a refused place, which doesn't name the cause; and after an old answer, events that the hub still holds would be passed over.
- **End the read after the first such answer.** It is quicker. But one old answer would end a sound read.
- **Wait at the hub all the same.** It might come as far as N one day. But everything that it had before would be passed over, and nobody would hear that it is another one.
