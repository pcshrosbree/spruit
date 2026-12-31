# 0174. The limit for the hub runs until the place is proven

> *After a break, a read has five minutes by default to get back into the hub. By the old rule, that time stood still as soon as a receiver was open. But an open receiver doesn't have to bring the last event back, and then the read could try for ever. Now the time runs until the reader has found its place again. Only then does the connection count as repaired.*

- **Status:** Accepted
- **Date:** 2026-12-30
- **Deciders:** Peter Shrosbree, by delegation
- **Supersedes in part:** [0110](0110-when-a-live-reads-connection-to-the-hub-breaks.md): when the limit of point 2 stands still, when the connection is repaired by point 3 (also where its consequences speak of that), when the strategy's elapsed time and time left stand still by point 15, and that a wait is abandoned by point 16 as soon as the time is up
- **Adds to:** [0166](0166-when-a-live-read-hears-nothing.md)
- **Issue:** [#40](https://github.com/pcshrosbree/spruit/issues/40)

## Context

By 0110, the limit runs "while the read needs the hub and has no open receiver". The connection is repaired when an event has come that the program hasn't had, or when the receiver has stayed open for 30 seconds.

*For example,* a read has given out event 200, and the connection breaks. The hub opens the new receiver at once, but it brings nothing. The answer time runs out, and the hub gives no useful answer to the question how far the partition goes. That is a failed try (0166, point 7), and the next one begins. If this goes on, only the short moments of each opening count for the limit. The read can try for hours. And if the receiver stays open for 30 seconds before the try has failed, the connection even counts as repaired, and the full limit begins again.

A receiver that is open isn't what the read needs. It needs its place: the hub has to show that the read can go on behind event 200.

## Decision

1. **The limit runs while the read needs the hub and has no open receiver, and also while an open one has to bring something within the answer time.**
   - That is so when the reader has opened the hub again after a break or a silence. 0166 says what has to come then, and [0170](0170-a-lost-place-behind-an-unreadable-event.md) and [0171](0171-where-the-hub-is-opened-again-behind-an-unreadable-event.md) say it for events that couldn't be read. If nothing comes and the reader asks the hub, the limit runs until that question is settled. If the limit is over meanwhile, the answer still counts, and the read ends only if it doesn't help. Where nothing has to come after the opening, as at a start that has no event to go on from yet, the limit stands still as soon as the receiver is open.
   - *The place is proven* once that has come, and the limit stands still. It is so too if nothing has come and the reader stays on that receiver by the rules of 0166: the hub has confirmed the place, a gap item without a *next found* covers the break, or at a start nothing is missing.
   - *At a start,* before any break or silence, the limit stands still as soon as the receiver is open. That holds also if an event is still to be compared when it comes: the hub may have removed that one, and then it never comes.
2. **The connection is repaired if the receiver has been open for 30 seconds and the limit stands still.** The 30 seconds count from the opening. An event that the program hasn't had repairs it at once, as before.
3. **The time left that the retry strategy hears stands still with the limit,** and so does the elapsed time. If the limit is over while the hub is being asked, the strategy hears how the try ended only once that is settled.
4. **After a stall of Capture, the limit is only about opening the receiver,** as ITEM-25 has it already. It stands still while the reader waits on that receiver for the hub's answer.

## Consequences

- **A read that can't find its place ends when the limit is over,** with the error of 0110. By 0110's words, it could go on trying for ever.
- **Waiting for the next event still has no limit,** once the place is proven.
- **A sound read can still end after a break.** On a quiet partition, that is so if the hub has removed the last event and gives no useful answer, as where HTTPS isn't let through (0166). And it is so if the limit is over before the place is proven or the hub is asked, for example because the program has set a limit that is shorter than the answer time, or because the connection breaks again and again before it is repaired.
- **A program that has set no limit can still try for ever,** if its retry strategy lets it. That is its choice.
- **On a quiet hub, a strategy can hear `Answered` later than 30 seconds after the opening,** if the place is proven only then.
- **No code changes with this record.** After a break behind an event that the program has had, both languages do this already.
- **The specification changes with this record,** in ITEM-25. So do the pages on the [interface](../design/api.md#when-the-connection-to-the-hub-breaks) and on [telemetry](../design/telemetry.md#log-events).

## Alternatives considered

- **Let the limit stand still while any receiver is open,** as 0110 has it. Then a hub that opens and brings nothing keeps the read trying without an end.
- **Count the 30 seconds from the moment at which the place is proven.** That would need a second clock and gains little: a receiver whose place is proven has shown that it works.

## References

- [ITEM-25](../../spec/stream-items.md#the-connection-to-the-hub), "The limit" and "Repaired".
