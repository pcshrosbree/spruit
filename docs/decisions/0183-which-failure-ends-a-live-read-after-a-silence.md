# 0183. Which failure ends a live read after a silence

> *After a silence, the reader asks the hub a question, and the program's own retry strategy fails over it. At the same moment, an event comes that would end the read too. A read ends with one error only. It is the failure of the strategy, since that shows a mistake in the program, and a later read can still meet the event.*

- **Status:** Superseded in part by [0200](0200-which-error-ends-a-read-when-several-wait.md)
- **Date:** 2026-12-31
- **Deciders:** Peter Shrosbree, by delegation
- **Adds to:** [0093](0093-more-exact-rules-for-waiting-and-trying-again.md), which leaves open what follows if a strategy throws while the read is ending anyway; [0141](0141-a-gap-item-at-a-start-comes-before-a-lack-of-memory.md), which leaves a read with the hub to a rule of its own; and [0166](0166-when-a-live-read-hears-nothing.md) (point 6)
- **Supersedes in part:** [0062](0062-another-event-under-the-same-number.md) (point 10), [0069](0069-the-good-events-before-a-bad-one-are-delivered.md) (point 6), [0161](0161-a-second-question-to-the-hub-at-a-start-at-a-number.md) (points 2 and 4), [0165](0165-events-that-are-gone-at-a-start-at-a-time.md) (points 2 and 4), [0176](0176-the-hub-is-asked-again-at-a-start.md) (point 5) and [0180](0180-what-settles-a-look-at-the-newest-event.md) (points 2 and 3): that a live read ends with the error that each of them names. If the question after a silence has failed as point 1 says, the read ends with that failure instead
- **Issue:** [#40](https://github.com/pcshrosbree/spruit/issues/40)

## Context

**After a silence, the reader asks the hub for its newest event** (0166). For that it may need a new token, and before it fetches one, it asks the program's own retry strategy. If the strategy throws or panics there, "the read ends with that" (0166, point 6). In .NET, memory can also run out.

**The receiver stays open meanwhile.** So something else can happen that would end the read as well. *For example,* the program has had event 44, and nothing has come for a minute. The reader asks the hub, and the strategy throws. Before the program has heard of that, 45 and 46 arrive, and 46 has no time that can be used. Does the read end with the strategy's exception or with the error for 46?

**At a jump and at the first event of a read, the older records settle it.** If the question fails there in a way that ends the read, the event that it was about doesn't come out ([0163](0163-events-that-the-hub-removes-under-a-live-read.md), point 4, and 0176, point 2).

## Decision

*The failure* is an exception or a panic of the program's own strategy over the question after a silence, or a lack of memory in that question.

1. **If the reader knows of the failure when something else would end the read too, the read ends with the failure.** That something else is one of these:
   - an event that can't be used, or whose number doesn't rise;
   - a check that would end the read with `position-mismatch`, as when the hub has another event under a number that the reader knows;
   - a question about the first event of the read that has failed too, or has had no useful answer in time.
2. **The good events in front come out first,** as before every other error. In the example, the program gets 45 and then the strategy's exception.
3. **A gap item that is settled by then comes before the failure.** The failure takes the place of the error that would follow the item, as a lack of memory does in 0141. The item is settled once every check that the rules ask for before it has been made. One that still needs the answer to a question that has failed isn't settled, and doesn't come.
   - *Settled without the failed question:* `position-mismatch`, wherever the ordinary rules give it. And in a read of the hub alone, `live-position-missing` behind a break: the number of the first event that comes shows that the last one has gone.
   - *In a read that may use the files,* a lost place isn't settled before the reader has looked for it in both sources ([0057](0057-where-a-live-read-goes-on-after-it-has-lost-its-place.md)). That look isn't built yet.
   - *Not settled:* `start-unavailable` or an item at a jump, as long as the reader still needs an answer for it.
4. **The reader never waits for a failure.** If the question after the silence is still out when something of point 1 ends the read, the reader drops the question, and the read ends as it would have without it.
5. **In Rust, a lack of memory counts here where Spruit itself asks for the memory.** Elsewhere, an allocation that fails ends the process ([0130](0130-more-exact-rules-for-reading-files-from-storage.md), point 13).

**This isn't about a failure as the strategy hears that the connection is repaired.** That stays as [0110](0110-when-a-live-reads-connection-to-the-hub-breaks.md) (points 15 and 16) has it: nothing of the event that repaired it comes out, no gap item either.

## Consequences

- **A mistake in the program's strategy no longer hides behind a bad event.**
- **The program doesn't hear of the bad event in this read.** A read that goes on from the last event reports it if it meets it again. That is so for an event that can't be used, as long as the hub keeps it. One whose number didn't rise can stay away once the hub is opened anew. A program that always begins at the newest event may never hear of either.
- **A gap item can come out here without the event behind it,** as before every error that ends a read. 0163, point 5, lets the two come out only together. That rule is about the items that the check of a jump itself brings, one for a lost place included, and it stays as it is for them. It isn't about an item for a mismatch, nor about one for a lost place that shows without that check, as behind a break.
- **After `position-mismatch`,** the program knows that the hub has another history, but it doesn't get the details of the two events.
- **The specification changes with this record,** in ITEM-18. No shared case shows it, since none of their steps makes a question fail. Each language has tests of its own.

**Not settled here:** what follows if the strategy throws as it hears that the wait for a dropped question is abandoned (point 4). 0093 leaves that open, and it stays so. As every failure of a strategy that the program doesn't get, it has to show in Spruit's telemetry ([0132](0132-when-a-fault-stops-the-fetch-of-a-token.md), point 9).

## Alternatives considered

- **End with the event's error, and show the failure only in telemetry.** The program would hear of the bad event at once. But a broken strategy could go unnoticed for a long time.
- **End with the failure, and leave a settled gap item out too.** It is one rule for this and for the repair. But the reader has seen that events have gone, or that the hub has another history, and wouldn't say so.
