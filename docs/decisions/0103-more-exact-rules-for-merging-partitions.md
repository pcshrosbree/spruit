# 0103. More exact rules for merging partitions

> *A model of the merge rules found no fault in them, but places that can be read in two ways. This record settles them. The merge looks once whether a silent partition is passed over. The first failure that it receives ends the stream, a broken promise about times included. A gap item that it has received goes before any further event. And a partition is sure of room for its next item only when the program would otherwise have to wait.*

- **Status:** Accepted
- **Date:** 2026-12-26
- **Deciders:** Peter Shrosbree
- **Supersedes in part:** [0031](0031-a-gap-item-waits-in-its-place.md) (point 2), [0032](0032-how-a-merged-stream-ends.md) (point 5), [0033](0033-a-group-that-carries-on.md) (points 3 and 4) and [0095](0095-a-silent-partition-can-hide-that-another-has-failed.md) (point 3)
- **Issue:** none; it relates to [#31](https://github.com/pcshrosbree/spruit/issues/31)

## Context

Two programmers could read some of the merge rules in different ways, and then the .NET and the Rust library would differ in rare moments. No merge is written yet.

*Received* means here that the merge has taken an item from a partition's stream. A *promise* is a watermark: nothing earlier than this time will come from this partition.

## Decision

1. **The merge looks once whether a partition is passed over.** What it has received before that look counts first. For a merge that runs only while the program asks, so does what it can receive at that moment, as MERGE-20 says. When it then sees that the group's time is up, it is final which partitions are passed over, and a *step* begins: their gap items, and the one event after them. What the merge receives during the step, it acts on afterwards. Only a cancellation comes between.

   *For example,* A is silent, and B's event at 10:05 waits for it. The merge sees that the time is up, and then receives an event at 10:03 from A. The program still gets the gap item for A, and then B's event. Only then does the merge act on A's event, and work out its release time from B's (decision 0033).

   Decision 0095 let the step begin with its first gap item. Now it begins when the merge sees that the time is up.
2. **The merge acts on what it has received in the order in which it received it, and before it releases another event.** Only a step that has begun goes first.
3. **The first failure that the merge receives ends the stream,** and the error names that partition. An event or a watermark that breaks its partition's promise is such a failure too. It counts from when the merge receives it, and not from when the merge finds the fault.
   - *A broken promise:* once the merge has received it, no other event comes out, except the one of a step that has begun.
   - *An error:* from then on, the merge takes nothing more from any partition, also during a step. If a step has begun, it is finished. If the merge had received a broken promise before the error, the stream then ends for that one. Otherwise it ends as decision 0032 says.
4. **A gap item or mode change that the merge has received goes before any further event,** as soon as no event of its own partition stands before it unreleased. The one exception is a step that has begun. This holds while the stream is ending too. If several such items are due, the order between partitions is free, as before.
5. **A partition is sure of room for its next item, or its end, whenever a request of the program would otherwise have to wait,** under both policies. This is for every partition that has not ended and of which the merge holds no event. While the merge has something ready for the program, it need not ask such a partition. What a step would give is not ready before the merge has looked (point 1).
6. **Every gap item and mode change that the merge has received comes out before the error,** also if it stood behind a broken promise of its own partition.
7. **A failure behind a full memory** can stay unseen, as decision 0095 says for an error under *wait*. The same is so for a broken promise. And in a group that carries on, the merge may leave a partition unasked while it holds an event of it and its memory is full.
8. **Exactly one event belongs to a step.** Others follow by the ordinary rule.
9. **[Invariant 7](../design/invariants.md) says which gap items come before an error.** In place of "the consumer receives it before any later event of that partition, and before the stream ends with an error", it reads:

   > the consumer receives it before any later event of that partition. If the stream ends with an error, the consumer first receives every gap item that the merge has received. One that the merge has not received does not come in that run.

## Consequences

- **No event is lost by any of these rules.** An event that is given up at the end was never released, so no checkpoint has passed it. The next run can read it again, if it is still there. The known exception stays: a start that is worked out again can come after it ([decision 0066](0066-a-checkpoint-can-hold-a-start.md)).
- **The price of point 1:** now and then, a partition is passed over although its event came right after the merge had looked. The program gets a gap item for it, and the event can stand much later in the stream than its time says.
- **The price of point 5:** while something is always ready, the merge can hear of a partition's error much later, with no fixed limit. The old promise asked the merge to go on taking items while others waited for the program. Any number of gap items can come in a row, so that could need memory without a limit, which [invariant 13](../design/invariants.md) forbids.
- **A gap item's place among other partitions' events can still depend on when the merge receives it,** if its partition has made a promise after the last event. No partition does that yet (#31).
- **The specification changes** in MERGE-11, MERGE-16, MERGE-17 and MERGE-20. The shared cases can't show most of these moments, since they don't say what the merge receives within one step. So each library gets tests of its own when its merge is written.

**Not settled here:** what a watermark does that comes from a partition that is passed over (#31).

## Alternatives considered

- **Pass a partition over only with its gap item.** The order would be nicer now and then. But the merge would have to look twice, and what the program sees would depend on an even smaller moment.
- **Count a broken promise from when it is found,** as decision 0032 had it. The stream could then name a later error, and say nothing of the broken promise.
- **Let another partition's event go before a gap item that the merge has received.** A library could finish a batch. But the program could act on that event before it hears of the gap, and the two libraries could differ.

## References

- [MERGE-11, MERGE-16, MERGE-17 and MERGE-20](../../spec/merge.md): the rules in full.
