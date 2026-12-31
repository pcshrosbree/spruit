# 0170. A lost place behind an unreadable event

> *After a break, the reader looks in the hub for the last event that it gave out. If the hub no longer holds it, the place is lost, and a gap item says so. But the reader may have reported a later event as unreadable, and the hub may still hold that one. Then nothing is missing, and from now on no item comes.*

- **Status:** Superseded in part by [0171](0171-where-the-hub-is-opened-again-behind-an-unreadable-event.md)
- **Date:** 2026-12-30
- **Deciders:** Peter Shrosbree, by delegation
- **Supersedes in part:** [0057](0057-where-a-live-read-goes-on-after-it-has-lost-its-place.md), one half sentence of point 1: that a live reader has lost its place when the hub no longer holds the reference. That is no longer so if the hub still holds the event of point 1 below. All else in 0057 stays
- **Adds to:** [0113](0113-a-live-message-that-is-wrong-inside.md) and [0062](0062-another-event-under-the-same-number.md)
- **Issue:** [#40](https://github.com/pcshrosbree/spruit/issues/40)

## Context

By 0057, a live reader has lost its place when the hub no longer holds the *reference*, the last event that it gave out. An event that can't be read is never given out. A gap item stands in its place, and the reference stays the event before it (0113).

*For example,* the program has had event 44 and a gap item for 45, which can't be read. The connection breaks. By the time the reader opens the hub again, 44 has gone by age, and 45 comes first. By 0057, the place is lost, and a second gap item says that events may be missing between 44 and 45. That isn't so. A program that stops at gaps would stop for nothing.

At a jump in the numbers and at a silent link, an event that was reported counts as the last one already (0163 and 0166).

## Decision

*U* is the newest event behind the reference that the reader has reported as unreadable, if there is one. Its gap item has come out. An unreadable event that still waits behind a jump is none.

1. **If the reference has gone and the hub still holds U, the place isn't lost.** U has to come back with the same number, enqueued time and offset. No gap item comes, and the read goes on behind U. If a lower one comes first that was reported too, the reader looks on until U.
2. **If U has gone too, the place is lost,** as before. The gap item names the reference as the *last known* event, and not U.
3. **If another event stands under U's number, with another enqueued time,** that is another history, as for the reference (0062).

## Consequences

- **After such a break, a program hears of no gap if the hub still holds U,** since all events up to U have been given out or reported.
- **Where the reader opens the hub doesn't change,** and no checkpoint names U (0113).
- **Both languages change.** A shared case shows point 1.

## Alternatives considered

- **Give the item all the same.** It is simpler, but the item would say something untrue.

## References

- [ITEM-18](../../spec/stream-items.md#gap-items), "A lost place": the rule in full.
