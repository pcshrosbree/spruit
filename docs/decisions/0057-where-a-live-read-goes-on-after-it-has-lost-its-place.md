# 0057. Where a live read goes on after it has lost its place

> *A live reader can lose its place. The hub removes the last event that it delivered, or the link to the hub falls silent. The reader then looks for its place in both sources, Capture's files and the hub, before it reports a gap. If neither has it, there is one gap item, and the reader goes on with the earliest later event that either source can give it.*

- **Status:** Superseded in part by [0076](0076-a-resume-when-the-checkpoints-file-cannot-be-read.md), [0098](0098-when-only-the-offset-differs.md), [0162](0162-another-history-at-a-start-or-a-resume.md), [0170](0170-a-lost-place-behind-an-unreadable-event.md), [0186](0186-the-look-into-the-files-at-a-lost-place.md), [0187](0187-before-a-switch-after-a-stall-calls-events-lost.md), [0191](0191-more-events-are-remembered.md) and [0194](0194-the-hubs-next-event-can-come-before-the-one-in-the-files.md)
- **Date:** 2026-12-24
- **Deciders:** Peter Shrosbree
- **Supersedes in part:** point 8 of [decision 0054](0054-a-chosen-switch-needs-the-position-in-both-sources.md), for a reader that is live or resumes; and, for a reader that has lost its place since it went live, the rule in point 15 of [decision 0019](0019-event-fidelity-across-capture-and-the-hub.md) that it returns to the files only when they hold the reference
- **Issue:** [#27](https://github.com/pcshrosbree/spruit/issues/27), one part of it

## Context

[Decision 0054](0054-a-chosen-switch-needs-the-position-in-both-sources.md) settles the switches that a reader makes by choice. It left the forced ones as they were, and named two open cases. In both, the reader is live, and the last event that it delivered, its *reference*, is number 2000. Capture was switched on late, so the first file begins with 5000.

- **The hub has removed the reference.** It now holds only events from 3000 on. As the rules were worded, a reader would most likely have gone on in the files, at 5000. It would have skipped 3000 to 4999, although the hub still held them.
- **The link has stalled.** It has brought nothing for the set time, and the files hold a later event. The hub may still hold everything after 2000, and a new receiver could bring it. The rules did not say whether to try that first.

## Decision

1. **A live reader that has lost its place looks in both sources before it reports a gap.** It has lost its place when the hub no longer holds the reference, or when the link has stalled: it has brought nothing for the set time, and the files hold a later event. The first cause no longer counts once a gap item has reported it.
2. **If the files hold the reference, the reader goes on there,** with no gap item. That holds even if they end with it.
3. **If they do not, and the link has stalled, the reader opens a new receiver at the reference.** If this returns the reference and a later event in time, the reader stays live. The stream shows nothing.
4. **If neither holds it, the reader goes on with the earliest event after the reference that either source holds.** If both hold that event, it stays live. There is one gap item. Its bounds are the reference and the event that the stream yields next. Its reason names the source in which the reader goes on: `live-position-missing`, with no mode change, or `archive-position-missing`, after the mode change.
5. **The reader has that event in hand when it reports the gap.** So the hub cannot remove it in between, and the upper bound is always the next event that the stream yields.
6. **Wherever it goes on, it remembers the earliest later event that it found in the other source,** as in decision 0054, point 4. It keeps one event for each source: the lower one, if it still remembers one.
7. **It waits for the hub only for a set time** ([#28](https://github.com/pcshrosbree/spruit/issues/28)). The time runs from the opening of the new receiver until that brings an event after the reference. The reference alone does not count, or a receiver that brings only that could hold the reader for ever. If the time ends and the files hold a later event, the reader goes on there, as if the hub held neither the reference nor a later event. It does not wait for a file that is still to come.
8. **If neither source holds the reference, and neither has a later event,** the gap item has no upper bound, and the reader stays live and waits. That loss has now been reported, so it is no reason to change the source again. If files then bring a later event while the link brings nothing, the link has stalled, and points 2 to 7 apply. There is no second gap item.
9. **A resume follows points 4 to 8 if neither source holds the checkpoint's event.** If the files lack that event and hold a later one, the reader waits for the hub's answer for the same set time, and then goes on as if the hub held neither. If both hold the earliest later event, the program's choice of source decides ([decision 0053](0053-which-source-a-read-uses.md)): the hub for live first, whatever its limit, and otherwise the files.
10. **After a stall of Capture,** the switch to the hub follows [decision 0019](0019-event-fidelity-across-capture-and-the-hub.md), point 15, as before: there is a gap item if the hub does not hold the reference, even if the files do. If the reader loses its place later, while it is live, this record applies. It can then go on in files that do not hold the reference, with a gap item. And if the files bring a later event before that switch has an outcome, the reason for it is gone: the reader gives it up and goes on in the files, and the stream shows nothing.
11. **Not changed:** a files-only read looks at the files alone. Another event under the same number always gives a gap item.

## Consequences

- **In the first case the program gets a gap item with the bounds 2000 and 3000,** and then every event from 3000 on. **In the second,** it gets every event, if a new receiver brings them in time.
- **A program that stays too slow can lose its place again and again.** Each time that neither source holds it, there is one gap item, and the reader goes on with the oldest event that is left.
- **A gap can be larger than it had to be, in two cases.** If the hub stays silent for longer than the set time, the reader skips events that the hub may still hold. And if Capture is so late that its files have not reached the reference when the hub removes it, the reader goes on in the hub and skips events that a file might still have brought.
- **If the files end with the reference, the reader waits for the next one.** The program gets its events later than from the hub, but without a gap at this switch. If Capture has stalled, decision 0019 takes the reader live, with a gap item if the hub does not hold the reference.
- **[Stream items](../../spec/stream-items.md) changes with this record:** ITEM-12, ITEM-18 and ITEM-19, and both cases are there as expected outputs. The shared cases come with [#19](https://github.com/pcshrosbree/spruit/issues/19).

**What rests on a measurement.** That a receiver opened at a lost position begins at the hub's oldest event was seen in one run, with one client ([spike C](../../spikes/results/spike-c.md#a-start-at-a-position-the-hub-no-longer-keeps)). It is to be measured again ([#12](https://github.com/pcshrosbree/spruit/issues/12)). The rule does not need it: a reader would then have to find that event in another way.

**Still open:** how the reader learns that the hub holds nothing any more, and the reason of a gap item with no upper bound ([#40](https://github.com/pcshrosbree/spruit/issues/40)); and what it does when a file cannot be read ([#27](https://github.com/pcshrosbree/spruit/issues/27)).

## Alternatives considered

- **Always go on in the files.** It is simple, and it skips events that the hub still holds.
- **Always stay live.** It skips events in the opposite case, when the files hold 2500 and the hub begins with 3000.
- **After a stalled link, go to the files at once.** It is quicker, but it gives up events that a new receiver could bring.
- **Wait for files that have not reached the reference yet.** It could save events when Capture is only late. But the hub removes more events while the reader waits.
- **End the stream with an error.** A program could not miss it. But the gap item says the same, and a program that wants to stop can do so when it gets one.
