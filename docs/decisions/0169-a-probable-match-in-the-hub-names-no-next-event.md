# 0169. A probable match in the hub names no next event

> *If only an event's offset differs, the reader goes on and a gap item says that the match is unproven. By decision 0098, the item names the next event if the reader has it in hand. In the hub, that depends on how the hub divides its deliveries, so the same events could give two different streams. There, the item now never names a next event.*

- **Status:** Accepted
- **Date:** 2026-12-30
- **Deciders:** Peter Shrosbree, by delegation
- **Supersedes in part:** [0098](0098-when-only-the-offset-differs.md), on the *next found* of `position-unproven` (point 3), for a match in the hub
- **Issue:** [#40](https://github.com/pcshrosbree/spruit/issues/40)

## Context

By 0098, the *next found* of a gap item with the reason `position-unproven` is the next event that the reader has in hand to deliver, or `null`.

**In the files, that is the same in each run.** In the hub it isn't. *For example,* a program goes on after event 42, and the hub has 42 with another offset, and 43 and 44 behind it. If 42 and 43 come in one delivery, the item names 43. If 42 comes alone, it names nothing.

A shared case for this showed that the two libraries differ, too: .NET named 43, and Rust named nothing. Both must give the same stream for the same events.

## Decision

1. **After a probable match in the hub, *next found* is `null`,** whatever the reader has in hand. That holds if a read goes on after an event, from a checkpoint or at the switch from the files to the hub.
2. **On a resume *at* an event, or a start at an offset, it is that event, as before.** The hub's first message brings it, so it doesn't depend on the deliveries.
3. **In the files, 0098 holds as it is.**

## Consequences

- **The item depends on the events alone,** and no longer on the hub's deliveries. A shared case shows it.
- **It says a little less.** No program loses a bound by that: 0098 says that the bounds of this item limit nothing. The next event follows as usual.
- **.NET changes,** and Rust stays as it is.

## Alternatives considered

- **Wait for the next event, and always name it.** On a quiet partition, the item would come late or never.
- **Leave it as it is.** Then the two libraries may differ, and no shared case can cover the item.

## References

- [ITEM-18](../../spec/stream-items.md#gap-items), "A probable match": the rule in full.
