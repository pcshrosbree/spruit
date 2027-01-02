# 0180. What settles a look at the newest event

> *A read has started and got no event yet. The hub names a newest event with a lower number than before. So the reader opens the hub at the event that it knows of, to see whether it is still the same hub. This record says what holds if that look fails, or brings something unexpected. Without it, a hub that was made again could give its own events, and nothing would say so.*

- **Status:** Superseded in part by [0182](0182-a-damaged-event-where-a-read-of-files-and-hub-begins.md), [0183](0183-which-failure-ends-a-live-read-after-a-silence.md), [0185](0185-the-receiver-of-a-look-is-kept-where-the-read-begins.md), [0188](0188-what-a-look-at-the-hub-has-shown-at-a-start-at-a-time.md) and [0200](0200-which-error-ends-a-read-when-several-wait.md)
- **Date:** 2026-12-30
- **Deciders:** Peter Shrosbree, by delegation
- **Supersedes in part:** [0166](0166-when-a-live-read-hears-nothing.md) (point 8, "If M has a lower number than E"): it says of a look that brings nothing only that it is a failed try
- **Adds to:** [0110](0110-when-a-live-reads-connection-to-the-hub-breaks.md) and [0165](0165-events-that-are-gone-at-a-start-at-a-time.md) (point 5), which refers to that rule
- **Issue:** [#40](https://github.com/pcshrosbree/spruit/issues/40)

## Context

*N* is the number at which the read starts. *E* is the newest event that the hub named when the reader looked for the start, or at a start at a time the newest one that the reader knows from the hub. At a start at a time, the look also comes if the hub names the number of E with another time (0165, point 5). All that is said here holds for that look too.

**The look is there to find another history.** *For example,* a read starts at 3, and the hub names 5. Nothing comes, and after the silence time the hub names 2. Its answer may be old, or the hub was deleted and made again. The reader opens the hub at 5. A hub that was made again refuses that place, or has another event there. Then the read ends with an error.

**But the look can fail for a passing reason,** as when the hub is busy or the link breaks. 0166 calls that a failed try, and doesn't say where the next one opens. The general rule for a break before the first event is that the reader makes the start again. Then it would open at 3. By then, the new hub can have come to 3 and give its own 3 and 4. The program would take them for the ones that it asked for, and never hear that the old ones have gone.

## Decision

1. **The look stays open until something settles it.** These things do: E itself, a later event, another event as in point 2, a refused place, or an event as in point 3. Until then, the reader opens every next receiver at E again, whatever has ended the last one. Each of them is still this look. One that brings nothing settles nothing: it is a failed try, and the next receiver opens at E again.
   - *While a gap item with no next event covers the start,* nothing has to come. If the look brings nothing then, it is no failed try, as in 0166 (point 5). It is over, the reader keeps that receiver, and a later one opens at the place of the start. That is safe: the item covers everything up to the next event, whatever its number, so the program has heard that events may be missing. A look that fails in another way, as when the opening fails or the link breaks, stays open here too.
2. **An event with a lower number than E shows another history,** just as another event under the number of E does. The hub was asked for E and what follows. The read ends with a gap item with the reason `position-mismatch` that names neither event, and the error of that name with E and the event that came. If the hub refuses the place, the error names E and the event that the hub has named, as in 0166. If the hub has named none, since the partition never had an event there, the error names E and says so.
3. **If the event that comes can't be compared, the read ends with the error for that event alone.** That is so if its number can't be used, or if its number is that of E or a lower one and its time or its offset can't be used. No gap item comes before it: the receiver began at E, so it shows nothing about the events from N on. An event with a higher number than E counts as a later one, whatever can't be used in it, and the reader opens at the place of the start again. That is so at a start at a time too, where an event before the first one otherwise ends the read if its time can't be used. If the reader meets that event again behind the start, the usual rules hold for it.

## Consequences

- **A look that fails no longer hides a hub that was made again.** If there is no other try, the read ends with the error for the tries.
- **The look itself still has its limits** (0161, 0166). If the new hub has already come past E, and has left that number out or removed its event, a later event comes first, and nobody can tell. The read then goes on, and nothing says so.
- **A read can end although nothing is missing,** if a hub gives a lower number than the one that it was asked for. We haven't seen a hub do that.
- **.NET does all of this already.** So the rules land with Rust's start at a sequence number, which is built to them.
- **The specification changes with this record,** in ITEM-18 and ITEM-25. No shared case shows it: the hub of the cases can't be made again while a read runs, and none of its openings fails for a passing reason. The tests of each library do.

## Alternatives considered

- **Open at the place of the start after a failed look.** It is the general rule for a break, and it gives the loss that the example shows.
- **End the read when the look fails.** It would be safe. But a busy hub is no reason to end a read that can try again.
- **Pass over an event with a lower number and go on looking.** The look would then stay open until E's number settles it, which is safe too. But an event that the hub shouldn't give there is a reason to stop, and one rule for both languages is needed.
