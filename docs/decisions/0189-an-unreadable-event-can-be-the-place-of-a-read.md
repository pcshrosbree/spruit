# 0189. An unreadable event can be the place of a read

> *After a break, a live read goes back to its place in the hub. Two older records have a short rule for that. Three later ones made exceptions, and didn't name all that they change. This record does. With the exceptions, the program hears of some losses that it would otherwise miss, and in one case it is spared a needless warning.*

- **Status:** Accepted
- **Date:** 2026-12-31
- **Deciders:** Peter Shrosbree; points 1 and 2 by delegation
- **Supersedes in part:** [0110](0110-when-a-live-reads-connection-to-the-hub-breaks.md) (point 21): "If the hub has removed the event behind which or at which the read began, the rules for a lost place apply, with a gap item. If Spruit hadn't found such an event yet, as with a start at the earliest event before anything has come, it makes the start again, and there is no gap item." And [0113](0113-a-live-message-that-is-wrong-inside.md) (point 6), the first half of the sentence: "The last event given out stays the one behind which Spruit goes on"
- **Adds to:** [0170](0170-a-lost-place-behind-an-unreadable-event.md), [0171](0171-where-the-hub-is-opened-again-behind-an-unreadable-event.md) and [0180](0180-what-settles-a-look-at-the-newest-event.md), which have these rules already, and don't name these passages
- **Issue:** [#40](https://github.com/pcshrosbree/spruit/issues/40)

## Context

**Some messages can't be read.** If Spruit can't read an event that it would otherwise give out, but can use its number, enqueued time and offset, a gap item comes in its place. The program decides whether the read goes on (0113). In the examples below, it does. By 0113, the read then goes on behind the last event that was given out. By 0110, a read makes its start again after a break if it hasn't found an event yet at which or behind which it begins.

**Both can hide a loss, or report one that didn't happen:**

- *Only gap items so far.* A program starts at the earliest event. 5 and 6 come first, and neither can be read. The connection breaks, and the hub removes 5, 6 and 7. If the read really began anew, it wouldn't know of 6 any more. The program would get 8, and nothing would say that 7 is missing.
- *An event has been given out.* The program has had 44, and a gap item for 45. The connection breaks, and the hub removes 44. If only 44 counted, a second gap item would warn of a loss, although nothing lies between 44 and 45.
- *A look at the newest event.* A program starts at the number 3, and the hub has named 5 as its newest event. Nothing comes, and after a silence the hub names 2. So the reader opens the hub at 5, to see whether it is still the same one (0180). The connection breaks before that look has an answer. If Spruit made the start again at 3, a hub that was made again could give a 3 and a 4 of its own, and nothing would say so.

## Decision

1. **As long as the read has no reference, but has reported an event as unreadable, the reader opens the hub at the newest of these,** that event included, and doesn't make the start again. That holds after a break and at a silent link. The *reference* is the last event given out or, before that, the one that the checkpoint names or that a start at an offset has found. It stays the reference also if the hub has lost it. The reader checks the event's number, enqueued time and offset. If a later event comes first, the rules for a lost place apply. A lower number ends the read with an error. 0171 and [ITEM-25](../../spec/stream-items.md#the-connection-to-the-hub) have the rule in full.
2. **If the reference has gone, but the newest event behind it that was reported as unreadable comes back, the place isn't lost.** That one has to have the same number, enqueued time and offset. No gap item comes for the break. That is so also before the first event that is given out, as behind a checkpoint's event. 0170 has the rule in full.
3. **While a look at the newest known event is open, the reader opens the hub at that event each time,** also after an opening that has failed, and doesn't make the start again. If a gap item without a next event covers the start already, a receiver that stays open and brings nothing ends the look. 0180 (point 1) has the rule in full.
4. **All else in these points stays.** The gap item for an unreadable event changes no checkpoint (0113). And a read that has no reference and has reported no event makes its start again, unless a look as in point 3 is still open.

## Consequences

- **A warning can come that isn't due.** In the first example, let the hub still hold 7. The reader opens at 6, and the hub gives 7 first. The program can get a warning about missing events before 7, although it has lost only 5 and 6, and has heard of both already.
- **A program can wait longer for its first event,** until the look at the newest known one has an answer.
- **Nothing changes in the specification or in the code.** ITEM-18 and ITEM-25 have these three rules already.

## Alternatives considered

- **Let the older rules hold as they stand.** It is one plain rule. But then a loss can go without a sign, as in the first and the third example. A needless warning is better than a missing one.
