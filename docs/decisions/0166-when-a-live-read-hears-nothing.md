# 0166. When a live read hears nothing

> *A live read that hears nothing for a while can be on a quiet partition. Or the link has stalled, or the hub has removed events that the program never got. So after the silence time, the reader asks the hub for its newest event. If that isn't the last one that the reader had, it opens the hub anew at its place and looks. What comes there says how the read goes on, and if nothing comes, a gap item says that events have gone. The same question keeps a sound read alive when the link breaks on a quiet partition.*

- **Status:** Superseded in part by [0176](0176-the-hub-is-asked-again-at-a-start.md), [0180](0180-what-settles-a-look-at-the-newest-event.md), [0185](0185-the-receiver-of-a-look-is-kept-where-the-read-begins.md), [0187](0187-before-a-switch-after-a-stall-calls-events-lost.md), [0191](0191-more-events-are-remembered.md) and [0200](0200-which-error-ends-a-read-when-several-wait.md)
- **Date:** 2026-12-30
- **Deciders:** Peter Shrosbree, by delegation
- **Settles:** the open points of [0063](0063-a-hub-without-capture.md) and [0067](0067-the-readers-set-times.md) on a silent link: whether the reader looks for a stall on a hub without Capture, and whether the hub's newest event alone is a reason to open a new receiver
- **Supersedes in part:** [0110](0110-when-a-live-reads-connection-to-the-hub-breaks.md), on when a receiver that opens and stays silent is a failed try (point 7)
- **Adds to:** [0057](0057-where-a-live-read-goes-on-after-it-has-lost-its-place.md), [0161](0161-a-second-question-to-the-hub-at-a-start-at-a-number.md) and [0163](0163-events-that-the-hub-removes-under-a-live-read.md)
- **Issue:** [#40](https://github.com/pcshrosbree/spruit/issues/40)

## Context

**0163 notices events that the hub has removed only when a later one comes.** *For example,* the program has had event 44 and is busy for hours. Events up to 50 come, then the senders stop, and the hub removes them all. Nothing follows, so there is no jump. The program hears of 45 to 50 only when somebody sends again.

**A link can also stall:** the receiver stays open and brings nothing, although events come ([seen in production](../design/platform-facts.md#observed-behaviour-not-in-the-documentation)). If the read may use the files, a later event there shows it. Without them, only the hub can.

**The numbers alone can't tell what has happened.** Suppose that the hub names 45 as its oldest and its newest event. Then 45 is still there, or it has gone: the hub goes on naming its last event when nothing is left ([hub run](../../spikes/results/hub-run.md#when-nothing-is-left)). A new receiver can tell, since it gets what the hub still has.

**A break on a quiet partition has the same trouble.** The hub has removed the last event by age, and nobody has sent since. After a break, the new receiver opens and brings nothing. That counts as a failed try, so a sound read ends with an error in the end. A hub that gets events once a day and keeps them for a day can have that at each break in a pause.

## Decision

*L* is the last event that the reader has got, from the hub or the files, also one that it couldn't read. If it hasn't got any yet, L is the event at or behind which a resume goes on, or a start at or after an offset, once the reader has found the event with that offset. *M* is the newest event that the hub names.

1. **After the silence time of the live link (0067), the reader asks the hub how far the partition goes.** If the read may use the files, the reader looks there first, as before, and asks only if they hold no later event. If an event comes before the old receiver is closed, the usual rules hold for it, and the answer counts there only as an earlier one. At a silence, and after a break, each answer counts as it is, also if its newest number is lower than one named before: the rule of 0163 that such an answer is none holds at a jump alone. An answer that the partition never had an event counts like one with a lower number, if there is an L or an E (point 8).
2. **If M is L, with the same number and enqueued time, the partition is quiet.** Nothing comes out, and the silence time begins anew. It is different if L itself still has to come out, as at a resume *at* an event or a start *at* an offset. Then the reader hasn't got the event that the hub names, and in points 3, 4 and 7, M counts as later than L.
3. **If M is another event, whatever its number, the reader closes its receiver and opens a new one at L,** as after a break.
   - *If the hub gives L,* the place is right. The read goes on, and the stream shows nothing. If L still had to come out, it does now.
   - *If it gives a later event first, or another one under the number of L, or if it refuses the place,* the rules for a lost place or another history hold.
4. **If the new receiver gives nothing within the answer time, and M is later than L, everything up to M has gone from the hub.** The reader has lost its place. If the read may use the files, it looks there as 0057 has it, and goes on there if they hold L or a later event. There, M counts as a later event that the hub has held. So if no file brings one, the switch after a stall of Capture follows, with its gap item. If the read doesn't go on in the files, a gap item with the reason `live-position-missing` comes, with no *next found*, and the read goes on waiting on that receiver. If M has a lower number than L, or the number of L and another time, there is no item, and this is a failed try, as after a break (point 7).
5. **That item covers everything up to the next event, whatever its number, and nothing after it.** The next event comes out without a second item, also if the link has broken in between. Until then, the reader's place stays L, and a silent receiver there is no failed try. If the hub names the same M after another silence, nothing comes out.
6. **If the hub gives no useful answer, nothing comes out.** The log says so, and the reader asks again after another silence time. Before that, a question that failed is asked again only if another try can help, as at a jump (0163, points 3 and 4). If the program's own strategy fails meanwhile, the read ends with that, as there.
7. **After a break, the reader asks the same question if the new receiver gives nothing within the answer time.** At a start that has no L yet, 0161 (point 2) and point 8 hold instead.
   - *If M is L,* the reader waits, and it is no failed try. The hub has confirmed the place. So if the next event has the number after that of L, it comes out at once, and a higher number is a jump (0163).
   - *If M is a later event,* points 4 and 5 hold.
   - *If there is no useful answer, or M has a lower number, or the number of L and another time,* it is a failed try, as before. Only while an item of point 4 still covers the break is it none, whatever the answer (point 5).
8. **As long as there is no L, the reader asks in the same way, and opens the hub anew at the place of the start.** An unreadable event ends that too, since it is an L. *E* is the newest event that the hub named when the reader looked for the start.
   - *At a start at the number N, or at the newest event* (where N is the number after E, 0161): if M is numbered N or higher, the reader opens anew. If nothing comes, the item has the reason `start-unavailable` and names N as asked for. The first event then comes out without the second question of 0161 and without a second item. If the new receiver does bring an event, 0161 holds for it, and there the newest event of any earlier answer counts, and not only that of the first one.
   - *If N is higher than the number of E, and M is E itself or lies between the two,* nothing from N on has come. The reader waits, also after a break. There is no item, and it is no failed try. It is the same if there is no E, and the partition still has no event, or none from N on.
   - *If M has the number of E and another time,* the hub has another history, and this goes first. The read ends as in 0161 (point 2): a gap item with the reason `position-mismatch` that names neither event, then the error of that name with both.
   - *If M has a lower number than E,* this goes first too. The answer is old, or the hub has another history. The reader opens the hub at E to find out.
     - If E comes, with the same number and time, the history is the same. The reader opens at the place of the start again, since the hub can still hold events from there on.
     - If another event comes under the number of E, the read ends as above.
     - If a later event comes first, E has gone, and nobody can tell. The reader opens at the place of the start again.
     - If the hub refuses the place, it hasn't come to E yet, so it has another history. The read ends as above, and the error names E and M.
     - If nothing comes, it is a failed try.
   - *At the earliest event,* the reader opens anew if the hub names any event that it hasn't named after an earlier silence. That mends a stalled link. If nothing comes, there is no item, since the program has named no event, and it is no failed try.
   - *A start at a time* isn't settled here.

## Consequences

- **A program hears of events that the hub has removed, also if no later one comes.** These cases are left:
  - *At a start at the earliest event,* nothing says so before the reader has got its first one. A start at a time isn't settled here.
  - *While the hub gives no useful answer, or an old one that still names L,* only the next event can show the loss.
- **A stalled link mends itself after the silence time,** also on a hub without Capture, if the hub's answer names an event that the reader hasn't got. At a start at the earliest event, the reader tries that once for each event that the hub names.
- **A break on a quiet partition no longer ends a sound read,** if the hub gives a useful answer. It still can where the hub gives none, as where HTTPS isn't let through; and if an answer that lags and an L or E that has been removed come together.
- **It costs a question for each silent partition and each silence time,** and a new receiver if the hub names something else. By default, the silence time is one minute, plus a share of up to half a minute. Each partition draws its share anew for each silence, so that the partitions of a hub that fall silent together don't all ask at once. No measurement stands behind these numbers yet, and a run can change them.
- **An item can come although nothing is missing:** if the hub has removed L by age and still holds the next event, the look at L finds a later event first. That is so after every break.
- **What stays unnoticed:** a new event with the number and the millisecond of L; a hub that is made again right after it has confirmed L; and at a start at a number, a new hub that has already come past E when the reader asks, or that comes past it and removes the event with its number before the look.
- **The specification changes with this record,** in ITEM-18 and ITEM-25. Seven shared cases show the rule. None shows a stalled link or a hub that is made again, since the hub of the tests always gives what it has.

## Alternatives considered

- **Name the loss as a limit.** Then a program on a hub without Capture could wait for ever and not know what it has missed.
- **Decide by the hub's oldest number.** At a jump that works. In a silence, it can't tell an event that is still there from one that has gone.
- **A gap item if there is no answer.** Where HTTPS isn't let through, every quiet partition would get one, and hardly any has lost something.
- **Go on from M after the item.** The program has never had that event. The reader would wait for it to come back, or pass over it.
