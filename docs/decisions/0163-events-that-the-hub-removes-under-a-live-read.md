# 0163. Events that the hub removes under a live read

> *A live read can fall so far behind that the hub removes events before the reader has got them. The next event then has a higher number, which looks like a hole. So at such a jump, the reader asks the hub for its oldest number before the event comes out. If the hub no longer holds the last event, the reader has lost its place, and the rules for that hold. If no answer helps, a gap item says that nothing is proven, and the read goes on.*

- **Status:** Superseded in part by [0191](0191-more-events-are-remembered.md)
- **Date:** 2026-12-30
- **Deciders:** Peter Shrosbree
- **Supersedes in part:** [0028](0028-what-sequence-numbers-may-be-used-for.md) (points 1 and 2): one more case in which a step larger than one changes what the reader does
- **Adds to:** [0057](0057-where-a-live-read-goes-on-after-it-has-lost-its-place.md) (point 1): one more way to notice that the place is lost; and [0161](0161-a-second-question-to-the-hub-at-a-start-at-a-number.md), which has the same question for the first event of a read
- **Issue:** [#40](https://github.com/pcshrosbree/spruit/issues/40)

## Context

**A slow program stalls the reader** ([invariant 13](../design/invariants.md)), and the hub goes on removing old events. If the program needs longer for its events than the hub keeps them, the hub removes some that the reader hasn't got yet. We take it that an open receiver then goes on with the oldest event that is left, without an error. We have seen that only for a receiver that is opened anew ([spike C](../../spikes/results/spike-c.md#a-start-at-a-position-the-hub-no-longer-keeps)).

*For example,* the program has had event 44 and is busy for hours. Events up to 50 come, and the hub removes all up to 48. The next event is 49. By [invariant 3](../design/invariants.md), numbers have holes, so the step from 44 to 49 alone says nothing. The program would never hear of 45 to 48.

0057 already says what follows when a slow program loses its place. But the reader notices that only when it opens a receiver, and not while one is open.

**On ordinary hubs, numbers hardly ever have holes.** In our own runs, none was skipped. On a compacted hub there are holes by design.

## Decision

A *delivery* is the events that the reader has in hand when it asks. *L* is the number of the last event before a jump. That can be one that couldn't be read, the last one of the files, or the one behind which a resume or a start after an offset goes on.

1. **If the next event of a live read has a number above L + 1, the reader asks the hub for its oldest number before that event comes out.** Events before the jump come out first. If the event behind the jump ends the read anyway, as when its time can't be used, the reader doesn't ask. It doesn't ask either if another gap item is due there that covers the jump. An item for an unreadable event covers none, and neither does `position-unproven`: each speaks of one event. If the place is lost then, both items come: the one for the place behind `position-unproven`, but in front of the one for an unreadable event behind the jump.
2. **One answer serves the whole delivery,** since all of it was in hand before the question. It counts if its newest number reaches the greatest number in hand that can be used. For each jump:
   - *If the hub's oldest number is L or lower,* the hub still holds the event L, and has removed nothing behind it. It is a hole, and no item comes.
   - *If it is L + 1 or higher,* the reader has lost its place, and 0057 holds. If the read may use the files and they hold the last event, it goes on there. It lets go of what it has in hand behind the jump, and those events come again later. Otherwise a gap item comes, normally with the reason `live-position-missing`, and then the event.
   - *Every earlier answer in this read counts too,* also those at its start, and those that didn't reach the greatest number in hand. Of their oldest numbers and that of the answer itself, the greatest one counts. And if the greatest newest number that they named lies between L and the event behind the jump, the reader has lost its place, whatever the oldest numbers are: that event was there, and it didn't come. An answer without numbers changes nothing.
3. **An answer that doesn't reach that greatest number is none.** An answer whose newest number is lower than one that an earlier answer of this read has named counts as none. The reader asks again until the answer time is over, with at least a second between two questions. It does the same after a question that failed, if another try can help, as when the connection broke off or the hub was busy.
4. **If no answer helps, a gap item with the new reason `live-continuity-unproven` comes** at each jump of that delivery, and the read goes on. It says that events may be missing between its bounds, and that the reader couldn't find out. For the next half minute, jumps get that item at once, without a question, and that doesn't prolong the half minute. If another try can't help, as when the right to ask is refused or there is no token, the item comes at once too, and the reader doesn't use up the answer time. If the program's own strategy fails while a token is fetched for the question, the read ends with that, as at a start.
5. **A gap item and the event behind it come out together or not at all,** also over a break.

**At a start, 0161 stays as it is:** without an answer, the read ends with an error.

## Consequences

- **A program that is too slow hears of what it has missed,** as 0057 meant it, but only once a later event comes. If the hub has removed everything that the program hasn't had, and nobody sends anything new, there is no jump. The link is then as silent as on a quiet partition. Files that hold a later event show it ([ITEM-18](../../spec/stream-items.md#gap-items), "A lost place"). How the reader notices a silent link without files is still open ([0063](0063-a-hub-without-capture.md)).
- **It rests on an answer that isn't older than the delivery.** Nobody can tell if only its oldest number lags, and no earlier answer named a lost event, or a later one has named a greater number since.
- **If the hub gets another history while a receiver stays open, there may be no jump,** and this rule notices nothing. We haven't seen that. At forced promotions, the hub closed the links that we watched ([geo-replication run](../../spikes/results/geo-replication-run.md#what-a-reader-sees-of-a-promotion)).
- **Now and then, a gap item comes although nothing is missing:** if there was only a hole, and the hub has since removed the event before it. A program that stops at gaps stops there.
- **A question can cost some tens of milliseconds** at each delivery with a jump. On a hub with many holes, that slows a read down. There is one question at a time, so nothing piles up. A slow read that may use the files can go back and forth between the two there.
- **`live-continuity-unproven` is a new public reason,** in both languages. It is the counterpart of `files-continuity-unproven`.
- **The specification and the invariants change with this record:** invariants 3, 7 and 13, ITEM-1 and ITEM-18. The shared cases are a read that falls behind, one with two jumps in one delivery, and one behind an event that can't be read.

## Alternatives considered

- **Name it as a limit.** It needs no code. But an ordinary slow program would lose events, and nothing would say so.
- **End the read if no answer helps.** At a start that is bearable, since the program has had nothing yet. In the middle of a long read, one busy moment of the hub would end a sound one.
- **Use `live-position-missing` there too.** It needs no new name. But it says that the hub has lost the place, and in this case nobody has seen that.
- **Ask only if the last event is old enough to have been removed.** It saves questions on a hub with many holes. But it rests on the shortest time for which a hub keeps events, and on a clock that agrees with the hub's.
- **Let one answer free all later events for a while.** What came to the hub after the answer can't be removed so soon. It needs no such clock, but it rests on that shortest time too, and on a connection that hasn't broken since. It can follow if a run shows too many questions.
