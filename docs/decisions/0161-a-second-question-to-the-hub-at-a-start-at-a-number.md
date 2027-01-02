# 0161. A second question to the hub at a start at a number

> *A read starts at a sequence number or at the newest event, and the first event that comes from the hub isn't the next one. Then the reader asks the hub for its oldest number before it gives anything out. If the hub has removed events that the read should have had, a gap item says so first. At the newest event, the reader also looks whether that event is still the same. Until now, such a loss could look like a hole in the numbers.*

- **Status:** Superseded in part by [0164](0164-a-start-at-a-number-in-the-files-and-the-hub.md), [0176](0176-the-hub-is-asked-again-at-a-start.md), [0182](0182-a-damaged-event-where-a-read-of-files-and-hub-begins.md), [0183](0183-which-failure-ends-a-live-read-after-a-silence.md) and [0200](0200-which-error-ends-a-read-when-several-wait.md)
- **Date:** 2026-12-30
- **Deciders:** Peter Shrosbree, by delegation
- **Supersedes in part:**
  - [0055](0055-where-a-read-can-start.md) (points 1, 7 and 9): that the reader compares the number once, when it looks for the start; and that a start at the newest event, or at a number that lies ahead, brings no gap item
  - [0110](0110-when-a-live-reads-connection-to-the-hub-breaks.md) (points 21 and 22): what follows if the connection breaks before the first event of a read that began at the newest one
- **Makes more exact:** [0066](0066-a-checkpoint-can-hold-a-start.md) (point 6), on when a checkpoint names the first event (point 6); and 0110 (point 3), on when a connection is repaired (point 5)
- **Issue:** [#40](https://github.com/pcshrosbree/spruit/issues/40), its question on a loss at a start at a number

## Context

**A start at the number N has no event to compare with.** The program names a number, and numbers have holes ([invariant 3](../design/invariants.md)). So if the first event that comes has a greater number, that alone doesn't show whether N was never there or has been removed.

**So far, the reader compares N with the oldest event once, when it looks for the start** (0055, point 9). The hub can remove events after that, and before the first event has come:

- between its answer and the first event;
- while the reader waits for a number that lies ahead;
- while the connection is broken.

*For example,* the hub holds 40 to 44, and a program starts at 47. Before the receiver gives anything, events up to 50 have come, and the hub has removed all up to 48. The first event is 49. The program would hear nothing of 47 and 48.

**A start at the newest event has the same gap.** The hub names 44 as its newest. If 45 comes and is removed before the first event comes out, nobody hears of it.

**And the hub can become another one in that time.** It can be deleted and made again, or a failover can lose its newest events. Then new events get numbers that were given before, and the read could go on among them without a sign.

There is one more way for a start at a number. If the files end below N, and the hub's oldest event is above it, N isn't before everything that is held. So no gap item comes, although the events in between may be missing.

## Decision

E is the newest event that the hub names when the reader looks for the start.

1. **A start at the newest event goes on as a start at the number after E.** If the partition never had an event, that is the number 0. If E has the highest possible number, the read ends with an error at once, as a start after that number does.
2. **If N is greater than the number of E, the reader opens the hub at E, and not behind it.** That holds for both starts, the first time and after each break, until the first event is found.
   - *If E comes, with the same number and enqueued time,* it is passed over: it doesn't come out, brings no item, and doesn't count for the merge time. That is so too if it can't be read, or if its offset differs.
   - *If an event with the number of E and another time comes,* the hub has another history. The read ends with the error `position-mismatch`, after a gap item with that reason that names neither event. If that event's offset can't be used, the error can't name it whole. Then the read ends with the error for the offset instead, without that gap item.
   - *If its time can't be used,* nothing can be compared, and the read ends with the error for that.
   - *If E doesn't come,* that is no failure, and there is no limit for it. The hub may have removed it, and a quiet partition gives nothing.
3. **If the first event comes from the hub and has a greater number than N, the reader asks the hub for its oldest number.** It asks as soon as that event is there, and before anything comes out for it. An event that is passed over isn't the first one, so this holds until an event from N on has come.
   - *If the oldest number is N or above,* the gap item with the reason `start-unavailable` comes first. The number that it names as asked for is N, also at a start at the newest event.
   - *If it is below N,* the hub has removed nothing from N on, unless the first answer had named an event from N on that the receiver has gone past. Otherwise N was in a hole, and no item comes.
   - *Why N itself counts as removed:* the receiver has just gone past it. A hub that still held N would have given it, so an answer with exactly N doesn't fit. Most likely it is a little old.
   - *If the reader has two answers,* the greater of their oldest numbers counts. Within one history, that number never goes back, so a lower one is the older.
   - *If the first answer's newest number is N or above, but below that of the first event,* the gap item comes too, whatever the oldest numbers say. An event with that number was there, and the receiver has gone past it. This can't be so at a start that stands at E, since E is below N there.
   - An event that can't be read counts as the first event too. Its own gap item comes after the other one.
   - *If the first event has the number N,* the reader doesn't have to ask a second time.
4. **If that question fails, or gets no answer within the answer time, the read ends with an error that says so.** The event isn't given out. An answer that doesn't reach that event counts as none: one that says that the partition never had an event, or that names a newest number below that of the event. It is older than the event, so it doesn't show what the hub has removed since.
5. **An event that is passed over doesn't repair the connection.** Otherwise a hub that gives E and breaks each time would be tried for ever.
6. **The checkpoint before the first event stays as 0066 has it.** At a start at the newest event it names E with its three fields, and not the number after it. If there never was an event, it is a start at the earliest one. At a start at a number, it keeps the start as it was given until the answer is there. If the gap item comes, neither changes before the first delivery (0066, point 6).

## Consequences

- **If the first event comes from the hub, no event from N up to that one is missing without a sign because the hub has removed it,** however long the reader waits for that first event, and also if the connection breaks before it comes. If it comes from the files, everything stays as it was.
- **That rests on a second answer that isn't older than the event in hand.** Point 4 catches one whose newest number is too low. If only its oldest number were behind, nobody could tell, unless the first answer has named an event from N on that didn't come.
- **It needs a fresh answer.** If the hub's answer were a little behind its receivers, sound reads would end here with an error. With little traffic, we haven't seen that. Soon after a forced promotion, answers were late ([geo-replication run](../../spikes/results/geo-replication-run.md#what-a-reader-sees-of-a-promotion)).
- **Now and then, a gap item comes although nothing is missing:** if N was in a hole, and the hub has since removed everything before it. The hub's answer can't tell the two apart.
- **With files, the missing events can still be in one that Capture writes later.** The read has gone on in the hub by then and doesn't give them, so that gap item is right and not needless.
- **It costs one more question,** and its time, before the first event, and only if N itself doesn't come. A read can end there because the hub doesn't answer. Opening at E costs at most one message each time.
- **Another history can stay unnoticed:** if it begins after the reader has looked at E; if its event with the number of E has the same millisecond; if it has a hole at just that number, or has already removed its event there; or at a start at a number that isn't ahead of E, since that has no event to look at.
- **The specification changes with this record,** in ITEM-18, ITEM-19 and ITEM-25. Four shared cases show it: the hub removes events while a read waits for a number, at the newest event, and on a partition that never had an event; and in the fourth, the hub only leaves the number out.

## Alternatives considered

- **Compare with the first answer only,** as before. It costs nothing, but events can be missing without a sign.
- **Give a gap item whenever the first event isn't N.** It needs no question. But most such items would stand for a mere hole.
- **If an answer is older than the event, ask again until the answer time is over.** It would spare a sound read the error. But we have seen late answers only soon after a forced promotion.
- **Ask again only after a break.** The hub can remove events without one.
- **Open behind E, and never look at it.** That saves one message. But if the hub has another history by then, its event after E comes out as if nothing had happened, and the new events before it are missing without a sign.
- **Wait for E to come, and end the read if it doesn't.** A sound, quiet partition whose newest event has been removed would then end with an error.
