# 0190. A mismatch at a start after an offset names no next event

> *A read starts after the event with a given offset. The hub holds that event, and the files hold another one under its number. A gap item says so. It named the next event if the reader had it in hand. In the hub, that depends on how the hub divides its deliveries, so the same events could give two different streams. There, the item now never names a next event.*

- **Status:** Accepted
- **Date:** 2026-12-31
- **Deciders:** Peter Shrosbree
- **Supersedes in part:** [0062](0062-another-event-under-the-same-number.md) (point 6): "Its *next found* is the next event that the reader has in hand to deliver"
- **Issue:** [#40](https://github.com/pcshrosbree/spruit/issues/40)

## Context

*For example,* a program starts after the offset of event 42, in a read of the files and the hub. The hub has 42. The files have a different event with the number 42. A gap item with the reason `position-mismatch` says so, and the read goes on live behind 42.

By 0062, the item names 43 if the reader has it in hand. If 42 and 43 come in one delivery, it has. If 42 comes alone, it hasn't, and the item names nothing. Both languages must give the same stream for the same events, in each run.

## Decision

1. **At a start after an offset, the *next found* of a `position-mismatch` item is `null` if the read goes on in the hub,** whatever the reader has in hand. It then doesn't show whether a later event is ready.
2. **Everywhere else, 0062 holds as before.** A start *at* the offset names that event itself: the hub's first message brings it. In the middle of a read, and in the files, nothing changes.

## Consequences

- **The item depends on the events alone,** and no longer on the hub's deliveries.
- **It says a little less.** No program loses a bound by that: 0062 (point 7) says that nobody may work out from this item what is missing. The next event follows as usual.
- **[0169](0169-a-probable-match-in-the-hub-names-no-next-event.md) has the same rule** for the item `position-unproven`.
- **The specification changes with this record,** in ITEM-16 and ITEM-18. It lands with the start at an offset in a read of the files and the hub.

## Alternatives considered

- **Leave it as it is.** Then the stream depends on how the hub hands its events over, and the two languages can differ.
- **Wait for the next event, and always name it.** On a quiet partition, the item would come late or never.
