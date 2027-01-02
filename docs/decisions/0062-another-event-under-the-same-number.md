# 0062. Another event under the same number

> *Capture's files and the hub can hold two different events under one sequence number. Then they tell two different histories, and the numbers of one say nothing about the other. The reader reports this with one gap item. It goes on in the source that holds the event it knows, and delivers nothing from the other one until it finds its place there. If it cannot go on that way, the read ends with an error.*

- **Status:** Superseded in part by [0076](0076-a-resume-when-the-checkpoints-file-cannot-be-read.md), [0097](0097-capture-files-can-hold-two-histories.md), [0098](0098-when-only-the-offset-differs.md), [0141](0141-a-gap-item-at-a-start-comes-before-a-lack-of-memory.md), [0182](0182-a-damaged-event-where-a-read-of-files-and-hub-begins.md), [0183](0183-which-failure-ends-a-live-read-after-a-silence.md), [0186](0186-the-look-into-the-files-at-a-lost-place.md), [0190](0190-a-mismatch-at-a-start-after-an-offset-names-no-next-event.md) and [0200](0200-which-error-ends-a-read-when-several-wait.md)
- **Date:** 2026-12-24
- **Deciders:** Peter Shrosbree
- **Issue:** [#27](https://github.com/pcshrosbree/spruit/issues/27) and [#22](https://github.com/pcshrosbree/spruit/issues/22), one part of each

## Context

At every switch, resume and reconnect, the reader looks for its *reference* in a source: the last event that it delivered, or the checkpoint's event. It compares three fields: the sequence number, the offset and the enqueued time ([decision 0029](0029-positions-are-opaque-and-both-seam-checks-compare-three-fields.md)). The specification says that a gap item follows if the number is the same and another field is not. It left open the reason of that item, its bounds, and what the reader does next.

**How it can come about:**

- **A mistake in the settings,** such as the container of another hub, or a checkpoint of one hub used with another.
- **A hub that was deleted and made again** under the same name, beside the files of the old one.
- **Perhaps a forced promotion in geo-replication.** Events that had not reached the other region are lost, and Microsoft's documentation says that their offsets [can differ between the regions](https://learn.microsoft.com/azure/event-hubs/geo-replication#checkpointing-and-offset-management). Whether the new primary region also gives their numbers to other events is still to be tested ([#15](https://github.com/pcshrosbree/spruit/issues/15)).

**Why the other rules do not fit.** They rest on one order of numbers for both sources: a later number is a later event. Here that does not hold. An event with a higher number in one source may be older than the reference, or have nothing to do with it. So the reader cannot say which event of that source comes next.

## Decision

1. **A source *disagrees* from the moment when a check finds another event there under the reference's number:** one with another offset or enqueued time. It goes on disagreeing, also when the reader has moved on, until a check finds the reader's current reference there, with all three fields the same.
2. **When a disagreement is found, the other source has to hold the reference itself.** If it does, the reader goes on there, or stays there. At a switch by choice, that is the source which it is reading already. After a stalled link, it is enough that a new receiver returns the reference. If the other source does not hold it, or gives no answer within the set time, the read ends with an error.
3. **While a source disagrees, the reader looks there for its reference as usual, and uses nothing else of it.** Every check that the other rules ask for is made, at a switch by choice, at a forced one and when the reader has lost its place. One that finds the reference ends the disagreement, and the ordinary rules go on from there. Until then, the reader delivers no event of that source and remembers none ([decision 0054](0054-a-chosen-switch-needs-the-position-in-both-sources.md), point 4). Nor is a later event there a sign that the live link has stalled. For choosing where to go on, and for when the next check by choice is due, that source counts as having no later event. So a live reader that loses its place goes on with the hub's next event, and not with that of files which still disagree ([decision 0057](0057-where-a-live-read-goes-on-after-it-has-lost-its-place.md)).
4. **If Capture has stalled, the reader checks the hub as usual.** If the hub disagrees after that check, newly or still, the read ends with an error, because the files have run out. For noticing the stall, the hub's newest number counts even if the hub disagrees: it is the only sign there is.
5. **One disagreement gives one gap item,** with the reason `position-mismatch`, when it is found. That holds too if both sources disagree in one check. Another event found in a source that disagrees already changes nothing. If the read ends later because of a disagreement that was reported, no second item comes.
6. **The bounds of that item.** Its *last known* is the reference. Its *next found* is the next event that the reader has in hand to deliver. There is none if it has nothing in hand, or if the read ends. There is a mode change before the item only if the reader changes its source.
7. **It stands beside other gap items.** It covers no other break, and none covers it. Its bounds do not limit what may be missing: such an event can have any number. A program must not work out a range from them.
8. **Two different events can also share the number at which the reader would begin or go on,** without a reference to tell which one is right. That is so when it takes the earliest event of both sources at a fresh start, and when neither source holds the reference and both offer a next event. If those two have the same number, and another offset or enqueued time, the read ends with the error, after the gap item. That item has no *next found*, and a *last known* only if there is a reference.
9. **A start at an offset names its event.** That event takes the place of the reference in points 1 to 7. For a start at the offset it is delivered first, and the gap item has no *last known*. For a start after the offset it is the *last known*, and is never delivered ([decision 0055](0055-where-a-read-can-start.md), point 10).
10. **The error has a type of its own.** For each disagreement that still stands, it names the source and gives the reference and the other event as they were when the disagreement was found. For point 8, it gives the two events and their sources. Each event is given by its number, offset and enqueued time, and nothing of its contents. The reader keeps these details for the error alone.

A files-only read looks for its place in the files alone. So if they hold another event under a checkpoint's number, the read ends.

## Consequences

- **A reader that is well on one source stays well.** If old files disagree with a hub that holds its place, a live reader goes on. Once a check finds its place in the files, it can return to them as usual.
- **After the error, a person has to choose.** They can correct the settings, or start again at another place, such as a time a little before the trouble began. Events can then come twice, or be missing, and Spruit cannot tell which.
- **A restart begins from the saved checkpoint, and does not know of an earlier disagreement.** It reports one only if a check finds it again. If the checkpoint lies before the trouble, the restart can go on without a word in a source that never held some of the events delivered since. So a program that got this gap item should not take a smooth restart for proof that all is well.
- **If the offset or the time ever differs with nothing wrong, a read can end without need.** In all 57 events compared so far, both were the same in the files and on the hub (decision 0029). If that turns out otherwise, the comparison is corrected, and not this rule.
- **It catches only what the three fields show.** If two events agree in all three, the reader takes them for one. Whether that can happen after a promotion is part of [#15](https://github.com/pcshrosbree/spruit/issues/15).
- **[Stream items](../../spec/stream-items.md) changes with this record:** ITEM-14 and ITEM-16 to ITEM-19, with two more expected outputs. The shared cases come with [#19](https://github.com/pcshrosbree/spruit/issues/19).

**Not settled here:**

- **A hub whose numbers begin again below the reference,** as after it was made again. It then has no event under that number, so no check finds another one. How the reader notices belongs with the question how it learns that the hub holds nothing ([#40](https://github.com/pcshrosbree/spruit/issues/40)).
- **Files that themselves hold both histories,** because Capture went on in the new region. A later file could then begin with a number that an earlier one has passed ([#15](https://github.com/pcshrosbree/spruit/issues/15)).
- **The name of the error.**

## Alternatives considered

- **Go on at the other event, after a gap item.** The stream would then yield the same number twice, or go back, which [ITEM-1](../../spec/stream-items.md#event-batches) forbids. In a merged stream, the order could break.
- **Go on at the next higher number of the source that disagrees.** It looks harmless, and is the worst case for a hub that was made again: the reader would pass by every new event below its old number.
- **End the read at every disagreement.** It is simpler. But a healthy live reader would end at its first check of files that disagree, and after a restart at the next such check.
- **Forget the disagreement once the reader has moved on.** The next event would then be compared on its own. If the source did not have that number, the ordinary rules could lead the reader into the other history after all.
- **Give no gap item if the reader can go on.** The stream loses nothing in the source that it reads. But the other source may hold events that this one never got, and [invariant 7](../design/invariants.md) asks for a gap item when the reader cannot rule that out.

## References

- [Decision 0029](0029-positions-are-opaque-and-both-seam-checks-compare-three-fields.md): why three fields are compared.
- [Decision 0054](0054-a-chosen-switch-needs-the-position-in-both-sources.md), point 9, and [decision 0057](0057-where-a-live-read-goes-on-after-it-has-lost-its-place.md), point 11: another event under the same number always gives a gap item.
