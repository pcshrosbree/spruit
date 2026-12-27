# 0031. A gap item waits in its place in a merged stream

> *In a merged stream, a gap item keeps its place among its own partition's items. If the event before it is held back because another
> partition is idle, the gap item waits behind it. The consumer receives no later event of that partition before the gap item. But while the
> gap item waits, a consumer that only reads the stream is not told of the gap, and if the other partition stays idle, it may never be.
> Invariant 7 now says so.*

- **Status:** Superseded in part by [0033](0033-a-group-that-carries-on.md) and [0103](0103-more-exact-rules-for-merging-partitions.md)
- **Date:** 2026-12-21
- **Deciders:** Peter Shrosbree
- **Issue:** [#61](https://github.com/pcshrosbree/spruit/issues/61)

## Context

A [partition group](../design/groups-and-merge.md) merges the streams of its partitions. Under the *wait* policy, the merge releases an
event only when no other partition can still yield an earlier one. An idle partition therefore holds back later events of the others.

Suppose P and Q are merged, and Q has yielded nothing yet:

1. P yields event `e1`, a gap item, then event `e2`. The merge has received all three.
2. Q could still yield an earlier event, so the merge holds `e1`. The gap item belongs after `e1`.
3. Once Q has passed `e1`, for example by yielding a later event, `e1` and the gap item come out. If Q never does, both wait for as long as the merge goes on.

Before this record, [invariant 7](../design/invariants.md) said that the consumer receives a gap item whenever the reader cannot rule out a
break, with no word on when. The merge rule [MERGE-16](../../spec/merge.md#items-of-the-merged-stream) left this case open: either the gap
item had to go ahead of `e1`, or the invariant had to change.

Two facts bear on the choice:

- No event of P from beyond the break can reach the consumer before the gap item, wherever the gap item is placed. Events of other
  partitions can, even ones enqueued between the gap's bounds.
- No rule can deliver a gap item that the merge has not received. The merge reads ahead within a bounded budget
  ([invariant 13](../design/invariants.md)), so in a long stall it may stop reading P before it reaches the gap item.

## Decision

1. **A gap item keeps its place among its own partition's items in the merged stream.** It is yielded after the event before it has been
   released. While the merge goes on, it never goes ahead of that event, however long the event is held.
2. **Invariant 7 reads:**

   > **Gaps are never silent.** If the reader cannot rule out a break in continuity, the consumer receives a gap item. The item carries the
   > known bounds of the break and the reason. In a merged stream it keeps its place among its partition's items: the consumer receives it
   > before any later event of that partition, and before the stream ends with an error. While the event before it is held back, the gap
   > item waits too, without limit if another partition stays idle
   > ([decision 0031](../decisions/0031-a-gap-item-waits-in-its-place.md)).

3. **MERGE-16 follows,** and its open point closes.
4. **Not decided here: the end of the stream.** If a merged stream ends with an error while a gap item that the merge has received is
   waiting, the consumer still has to receive it first. The event before it may be one that the merge is not allowed to release. How the merge then keeps both
   rules is part of [MERGE-17](../../spec/merge.md#items-of-the-merged-stream), which stays open.

## Consequences

- The items of a partition that reach the consumer do so in their own order, and the promises about replay stay as they were.
- **A consumer that only reads the merged stream can be left untold.** While the gap item waits, it does not learn that P may have a break,
  and it may never learn. It gets nothing of P from beyond the break either, but P's silence does not tell it why.
- **A consumer that combines partitions by time** can act on another partition's later event without knowing of P's gap.
- **Telemetry can tell an operator who collects it.** It counts and logs a gap item when P's own stream yields it, not when the merge
  does ([Telemetry](../design/telemetry.md#a-gap-that-a-merge-holds-back)).
- **This choice may be reopened.** It matters because an idle partition can hold a group back without limit. Two open questions bear on that:
  when an idle partition may stop holding the others back ([#31](https://github.com/pcshrosbree/spruit/issues/31)), and what a group does when
  its policy is to *carry on* ([#23](https://github.com/pcshrosbree/spruit/issues/23)). Their answers may change what this case needs.

## Alternatives considered

### The gap item goes ahead of its partition's held events

Once the merge had received it, the consumer would have it at its next request, and invariant 7 would keep its words. But the item could
arrive before the event it says it follows, and before the mode change that explains it unless that went ahead too. Its place would depend on
timing, so two replays could differ.

### An early notice goes ahead, and the gap item keeps its place

This gives early news and keeps each partition's order. As an item of its own, the notice would be a fifth kind of stream item in both
languages, and its place would still depend on timing.
