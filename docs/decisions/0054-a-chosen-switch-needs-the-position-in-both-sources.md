# 0054. A chosen switch needs the position in both sources

> *The reader has two sources: Capture's files and the live hub. Before it changes from one to the other by choice, it looks there for the last event that it delivered. If that event is not there, the reader stays where it is, and the program notices nothing. This matters most on a hub whose Capture was switched on late: its files never get the older events, but the hub may still have them.*

- **Status:** Superseded in part by [0053](0053-which-source-a-read-uses.md), [0057](0057-where-a-live-read-goes-on-after-it-has-lost-its-place.md), [0098](0098-when-only-the-offset-differs.md), [0162](0162-another-history-at-a-start-or-a-resume.md), [0172](0172-a-check-of-the-hub-after-the-search-for-an-offset.md), [0182](0182-a-damaged-event-where-a-read-of-files-and-hub-begins.md), [0187](0187-before-a-switch-after-a-stall-calls-events-lost.md) and [0191](0191-more-events-are-remembered.md)
- **Date:** 2026-12-24
- **Deciders:** Peter Shrosbree
- **Issue:** [#27](https://github.com/pcshrosbree/spruit/issues/27), one part of it

## Context

The reader changes source for two kinds of reason ([ITEM-12](../../spec/stream-items.md#mode-changes)):

- **By choice.** It goes live because the program wants events sooner than the files bring them (`caught-up`). It goes back to the files because it is far behind (`fell-behind`).
- **Because it has to.** The hub no longer holds its position, the live link has stalled, or Capture has stalled.

At each change it looks for its *reference*, the last event it delivered, in the new source. The rules did not say what follows when that fails after a change by choice, while the old source could still go on. [ITEM-18](../../spec/stream-items.md#gap-items) had it as an open point.

**An example.** A hub holds the events from number 100. Capture was switched on later, so its first file begins with number 5000. A program starts at the earliest event:

1. The reader begins live, at 100, since only the hub holds it.
2. It is far behind the newest event, so it turns to the files.
3. The files hold later events, and not the reference. The check fails.

Nothing forbade a reader that then reported a gap and went on from 5000, although the hub still held every event in between.

## Decision

1. **As long as the reader can go on in the source that it is using, it leaves it by choice only after a check in the other one has passed.** The other source must hold the reference: an event with the same sequence number, offset and enqueued time ([invariants 4 and 5](../design/invariants.md)). To go back to the files, the reader must also find an event after it there. Otherwise it
   could switch back and forth without delivering anything.
2. **If the other source does not hold the reference, the switch does not take place.** The reader goes on where it is, with no mode change and no gap item. The failed check is counted in the metrics.
3. **The reader pauses for the check, and only for a limited time.** It delivers nothing more until the check has an outcome, so the outcome is always about the last event delivered. If there is none in time, for example because the hub answers nothing, the check is abandoned, and the reader goes on where it is. This time, and the one in point 5, are settings of [#28](https://github.com/pcshrosbree/spruit/issues/28). If a switch is forced in the
   meantime, the rules for that apply at once.
4. **The reader remembers the earliest later event that a check found,** if the check failed or was abandoned. It knows that this event exists:
   - If it would pass that event by without delivering it, it first yields a gap item with the new reason `known-event-missing`, unless another gap item already covers that break.
   - If the hub held it, it counts when the reader decides whether Capture has stalled, even if the hub has removed it since. A gap item with no upper bound suspends that until the next delivery. If the event is still ahead then, it counts again. Without this, one stall could force the same switch again and again.
   - Capture can count as stalled only when the files are exhausted, that is, when they hold no event after the reference. Decision 0019 means it so, and ITEM-12 now says it. Otherwise a reader that is far behind could go back to the files and leave them again at once, without end.
   - It remembers one event for each source: of the events after the reference that the check found, the one with the lowest number. It forgets that event once it has delivered it, or a later one, and not before, even if a gap item covers it: an earlier event can still come first. What else it may see during a check is not remembered. So the memory needed is small and fixed.
5. **When it checks again.** The next check in that source is due when all of this holds:
   - The reason for the switch still holds.
   - The reader remembers no event of that source. As long as it does after a failed check, that source cannot hold the reference.
   - If the last check there was abandoned, or found no later event, a set time has passed since it ended, whether or not the reader has delivered anything since. This limits how often the reader pauses to repeat such a check. After a failed check that found a later event, reaching that event can make another check due at once.

   The reader makes a check that is due before it delivers another event. Until one is due, it goes on delivering.
6. **On a resume, the same rules hold for the checkpoint's event.** The reader is in neither source yet. If one of them holds the event, it begins there, and the failed check in the other gives no gap item. What that check found is remembered as in point 4. If neither source holds the event, there is one gap item, as before.
7. **A start at the earliest event** begins with the earliest one that either source holds.
8. **A forced switch keeps its rules** ([decision 0019](0019-event-fidelity-across-capture-and-the-hub.md), point 15; ITEM-18).
9. **Another event under the same number** still gives a gap item, whatever the other source holds ([decision 0029](0029-positions-are-opaque-and-both-seam-checks-compare-three-fields.md)).

## Consequences

- **In the example, the program gets every event from 100 on.** The reader stays live until it has delivered 5000. Then it can go to the files, if it is still far behind.
- **On such a hub, a slow program can stay live for a long time,** with a receiver open, even if it accepts a long lag. If the hub removes the reader's position in the meantime, the switch is forced, and there is a gap item if neither source can go on from it.
- **Going live can be refused too.** If the hub keeps its events for a shorter time than Capture needs to write them, it may have lost the reference when the files run out. The reader then waits for the next file, and the program can get its events later than it accepts. If Capture has stalled, decision 0019 applies.
- **A check interrupts delivery,** at most for the time in point 3. Checking while it delivers would avoid that. But the answer would then be about an event that the reader has already passed, and each such case would need a rule.
- **What the reader remembers does not outlive it.** It is not part of a checkpoint. A resumed reader can learn it again from its own checks, if the event is still there.
- **[Stream items](../../spec/stream-items.md) changes with this record:** ITEM-10, ITEM-12, ITEM-14, ITEM-18 and ITEM-19. The example is there as an expected output that both implementations have to give. Shared test files for a partition's stream do not exist yet. They are [#19](https://github.com/pcshrosbree/spruit/issues/19)'s, and are to hold this example
  and cases for `known-event-missing`, for an abandoned check and for a resume.

**Not settled here:**

- **Where the reader goes on when neither source holds its position.** For example, the reader is live at 2000, the hub now holds only events from 3000 on, and the first file begins with 5000. The switch is forced, and there is a gap item. As the rules are worded today, a reader would most likely go on at 5000 and skip 3000 to 4999, although the hub still holds them
  ([#27](https://github.com/pcshrosbree/spruit/issues/27)).
- **A hole in the files after the reference,** such as when Capture was turned off and on again. The files hold the reference, so the reader may go back to them, or it is there already. Unless the reader remembers a hub event in the hole, it sees only a jump in the numbers ([#21](https://github.com/pcshrosbree/spruit/issues/21)), although the hub may still hold what is missing. If the reader can learn the hub's oldest position, and that is
  below the hole, the hub may still help.
- **A stalled live link while the files do not hold the reference.** The hub may still hold it, and a new receiver could go on. Which is tried first, and for how long, stays open in ITEM-18 ([#27](https://github.com/pcshrosbree/spruit/issues/27)).

## Alternatives considered

- **Report a gap and go on in the other source.** It is honest, but it loses events that the reader could have had.
- **Never go back to the files on a hub whose Capture began late.** It is simple, but needless once the position has reached the files. The reader also cannot always know when Capture began.
- **Settle the forced switches here too.** They need answers that are still being measured, such as what the hub returns for a position that it no longer holds ([#12](https://github.com/pcshrosbree/spruit/issues/12)).
