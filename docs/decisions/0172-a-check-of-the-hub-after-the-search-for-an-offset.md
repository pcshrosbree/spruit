# 0172. A check of the hub after the search for an offset

> *A read starts at an offset. The hub gives another, later event for it, and the files hold the right one. The reader begins in the files and remembers the hub's event. That event no longer keeps it from looking in the hub when the files have run out, since the search never asked the hub for the last event of the files. If that look finds another event, the reader remembers both.*

- **Status:** Superseded in part by [0187](0187-before-a-switch-after-a-stall-calls-events-lost.md)
- **Date:** 2026-12-30
- **Deciders:** Peter Shrosbree, by delegation
- **Supersedes in part:** [0054](0054-a-chosen-switch-needs-the-position-in-both-sources.md) (points 4 and 5). This record adds an exception to each, for an event that the search for an offset has found: it holds back no check, and the reader can remember one more event beside it
- **Adds to:** [0055](0055-where-a-read-can-start.md) and [0119](0119-a-start-at-an-offset-can-carry-the-number.md)
- **Issue:** [#40](https://github.com/pcshrosbree/spruit/issues/40)

## Context

Before a reader changes its source by choice, it checks that the other source holds the last event that it gave out, the *reference*. If the check fails, the reader remembers the later event that it found there. As long as it does, it makes no other check in that source: "that source cannot hold the reference" (0054, point 5).

That is right after a check. The reader has asked for the reference by its number, and has got the next event that the source holds. Everything between the two is missing there.

A start at an offset remembers an event too (0055). *For example,* a read starts at an offset and names the number 2 with it. The hub's first event with that offset is 5. The files hold event 2 with it, and end with 4. The hub holds 4 as well. The reader begins with 2 in the files and remembers 5. After event 4, it would like to go on in the hub.

By the letter of 0054, it may not look there. It would wait until a new file comes, or until the files have been silent for so long that they count as stalled. But the search asked for an offset, and not for a number. That the hub gave 5 doesn't show that it lacks 4.

## Decision

1. **An event that the reader remembers only from the search for an offset holds back no check.** One that a check has found does, as in 0054 (point 5).
2. **If such a check finds another event, the reader remembers both:** the one from the search and the one from the check. If it would pass either of them by without giving it out, a gap item comes first. One item can cover both. The reader forgets each when it has given it out, or a later one. There is never a third: as long as the reader remembers the one from a check, it makes no other check. When that one is given out or passed, a new check can find the next, also while the one from the search is still ahead.
3. **All else stays.** Each of the two counts when the reader decides whether the files have stalled. After a check that was abandoned, or that found no later event, the next one waits for the check interval.

*Why both:* in the example, let the files end with 3. The check finds 4, and the search had found 5. A new file then brings 4, 6 and 7. With 4 alone in mind, the reader would pass over 5 and say nothing, although it knew of it. The same can happen if the hub has removed 5 before the check, which then finds 6. Then a file with 4, 5 and 7 would hide 6.

## Consequences

- **Such a read can go on in the hub when the files have run out,** as soon as a check is due and passes. By the letter of 0054, it would wait, and the hub could meanwhile remove events that no file brings.
- **The memory stays small and fixed:** at most two events of the hub.
- **The specification changes with this record,** in ITEM-18. Three shared cases expect the switch already, such as [`at-an-offset-that-the-hub-gives-to-another-event`](../../testdata/live/at-an-offset-that-the-hub-gives-to-another-event/case.json). A new one shows point 2.
- **The rule is the same for a read that goes live first.** No shared case shows that yet.

## Alternatives considered

- **Keep the letter of 0054.** The rule would stay shorter, and one event would be enough. But such a read would hang behind the files, also on a partition whose files are complete.
- **Remember only the event with the lower number.** The other one could then go missing without a sign, as shown above.
- **Forget the hub's event after the search.** Then nothing would say so if the files pass it by.

## References

- [ITEM-18](../../spec/stream-items.md#gap-items), "A switch by choice": the rule in full.
