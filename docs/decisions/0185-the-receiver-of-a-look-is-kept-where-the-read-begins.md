# 0185. The receiver of a look is kept where the read begins

> *A read has got no event yet, and the reader has opened a receiver at the hub's newest event, to see whether it is still the same hub. If that look ends well, and the start would open its receiver at that very place, the reader keeps this one and doesn't open another. So it doesn't let go of events that it already has.*

- **Status:** Accepted
- **Date:** 2026-12-31
- **Deciders:** Peter Shrosbree, by delegation
- **Supersedes in part:** [0166](0166-when-a-live-read-hears-nothing.md) (point 8, "If M has a lower number than E") and [0180](0180-what-settles-a-look-at-the-newest-event.md) (point 3): that the reader opens at the place of the start again after a look that has ended well
- **Issue:** [#40](https://github.com/pcshrosbree/spruit/issues/40)

## Context

*E* is the newest event that the reader knows of, as in 0180. If the hub later names a lower number, or says that the partition never had an event, or at a start at a time also the number of E with another time, the reader opens a receiver at E, inclusive, to look whether the hub still has the same history (0166). The look ends well if E comes first, with the same number and time and an offset that can be used, or an event with a higher number. By 0166, the reader then lets go of what that receiver has brought, and opens another one at the place of the start.

**For some starts, that place is E itself.** A start at the newest event opens there, and so does one at the number of E, or at one that the hub hasn't come to yet ([0161](0161-a-second-question-to-the-hub-at-a-start-at-a-number.md)). *For example,* a read starts at the newest event, and E is 50. The look brings 50 and 51. The reader lets go of both and opens at 50 again. If the hub has removed 51 by then, the program can get a gap item for an event that the reader already had.

## Decision

1. **If the look ends well, and the reader would open at E, inclusive, for the start too, it keeps the receiver of the look.** It lets go of nothing that this one has brought. From there on, the rules for the start hold for it, as for a receiver that was opened for the start.
2. **Until both languages do so, [ITEM-18](../../spec/stream-items.md#gap-items) says that the reader *can* keep it.** Rust does so already. .NET still opens another one. The word becomes "keeps" in the commit that changes .NET.

## Consequences

- **At these starts, the read loses no events by opening the hub again,** and the hub is opened once less.
- **Until .NET follows, the two languages can differ here in rare moments:** in .NET, a gap item can come where Rust gives the event.
- **For every other start, nothing changes:** after a look that has ended well, the reader opens at the place of the start again.
- **No shared case shows it,** since the hub of the cases never names a lower number than before. Each library has tests of its own.

## Alternatives considered

- **Always open anew, in both languages.** It is one rule for all starts. But the reader would throw away events that the hub may remove in the meantime.
- **Leave the choice to each language for good.** The same input could then give two different streams, and Spruit promises that it doesn't.
