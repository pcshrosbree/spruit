# 0171. Where the hub is opened again behind an unreadable event

> *A read has met only events that it can't read, and has reported each one. Then the connection breaks, or falls silent. From now on, the reader opens the hub again at the newest of these events, and not at the start. So only that one is read again, and a hub that was made again usually shows itself.*

- **Status:** Accepted
- **Date:** 2026-12-30
- **Deciders:** Peter Shrosbree, by delegation
- **Supersedes in part:** [0170](0170-a-lost-place-behind-an-unreadable-event.md), one half sentence of its consequences: that where the reader opens the hub doesn't change
- **Adds to:** [0113](0113-a-live-message-that-is-wrong-inside.md), [0161](0161-a-second-question-to-the-hub-at-a-start-at-a-number.md) and [0166](0166-when-a-live-read-hears-nothing.md)
- **Issue:** [#40](https://github.com/pcshrosbree/spruit/issues/40)

## Context

After a break, a live reader opens the hub at the last event that it gave out, and checks that it comes back. An event that can't be read is never given out. A gap item stands in its place (0113).

*For example,* a read starts at the earliest event. 5 and 6 come first, and neither can be read. The program gets a gap item for each. Then the connection breaks. No event has been given out yet, and the start names none, so there is none to open the hub at. The rules say that the read goes on behind 6, but not where the reader opens the hub for that. It could open at the start again and pass over 5 and 6, or it could open at 6.

As long as the hub holds 6 and gives its events in order, the stream is the same. The two ways differ in two moments:

- *A long row of unreadable events* has to be read again from the start. That takes time, and the reader has only its answer time to find its place.
- *The hub was made again meanwhile.* From the start, any event of the new one can come first. At 6, the hub gives another event under that number, or refuses the place if it has none so high yet. We have [seen both](../../spikes/results/hub-made-again-run.md#a-hub-that-is-deleted-and-made-again) with a hub that was made again, on a Standard namespace.

## Decision

*L* is the newest event that the read has reported as unreadable.

1. **As long as there is no reference, the reader opens the hub at L, inclusive,** after a break and at a silent link. The *reference* is the last event given out or, before that, the one that the checkpoint names or that a start at an offset has found. It stays that also if the hub no longer holds it and a gap item has said so. An event that the hub named at a start at the newest event, or at a number ahead of it, is no reference (0161). Once L is reported, L takes its place, and also the place of a time at which the read started. L has to come back with the same number, enqueued time and offset. If it doesn't, the rules for a lost place and for another event under the same number hold, as they do for an event that was given out.
2. **If the first event has a lower number than L, the read ends with the error `sequence-number-not-rising`,** without a gap item for that. This is the rule for a receiver opened at the reference. So far it named only that one. It now holds for L too.
3. **If there is a reference, nothing changes.** The reader opens the hub there, as [invariant 4](../design/invariants.md) says, and looks for L from there on (0170).

## Consequences

- **A checkpoint still doesn't name L.** A program that is started again from one begins where that checkpoint says, and can get the gap items for 5 and 6 once more.
- **The specification changes with this record,** in ITEM-18, ITEM-22 and ITEM-25.
- **No shared case can show the place,** since a case doesn't say where the reader opens the hub. Each language has a test of its own.

## Alternatives considered

- **Open at the start again.** That needs no new place, but has the two weaknesses above.
- **Open at L also if there is a reference.** Invariant 4 names the last event given out, and would have to change. The gain is small, since the reader looks for L in any case.

## References

- [ITEM-25](../../spec/stream-items.md#the-connection-to-the-hub), "A break before the first event", and [ITEM-18](../../spec/stream-items.md#gap-items), "A silent live link".
