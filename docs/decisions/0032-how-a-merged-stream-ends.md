# 0032. How a merged stream ends

> *Under the wait policy, when one partition's stream fails, the merged stream of its group stops reading, releases the events that it still
> may, each with the mode changes and gap items behind it, and gives up the others for this run. It then yields the mode changes and gap
> items that are left, and ends with the error. A broken watermark ends it in the same way, but with no further events. A cancellation ends it at once, with nothing more. No invariant
> changes.*

- **Status:** Superseded in part by [0095](0095-a-silent-partition-can-hide-that-another-has-failed.md) and [0103](0103-more-exact-rules-for-merging-partitions.md)
- **Date:** 2026-12-22
- **Deciders:** Peter Shrosbree
- **Issue:** [#61](https://github.com/pcshrosbree/spruit/issues/61)

## Context

Under the *wait* policy, a [partition group](../design/groups-and-merge.md) releases an event only when no other partition can still yield an
earlier one. [Decision 0031](0031-a-gap-item-waits-in-its-place.md) says that a gap item waits behind such a held event of its own partition,
and that the consumer receives it before the stream ends with an error. It left open how, when the event may not be released.

Suppose P and Q are merged. The consumer has had P's event at 09:59, and Q's last event was at 10:00. All times are merge times.

1. P yields event `e1` (10:05), a gap item, then `e2` (10:09). The merge has received all three, and `e1` lets it release Q's event at 10:00.
2. Q could still yield an event from before 10:05, so the merge holds `e1`, and the gap item waits behind it.
3. Q's stream fails. Its partition does hold an event at 10:03, which this run never received.

Three facts bear on the choice:

- **No checkpoint passes a held event.** A checkpoint names only events that the merged stream has released
  ([decision 0017](0017-checkpoints-per-partition-committed-per-group.md)), so a resume from P's checkpoint starts before `e1`. Where a
  partition with no committed position starts is open ([#31](https://github.com/pcshrosbree/spruit/issues/31)).
- **The next run may not report the gap again.** A gap item is in no checkpoint, and the next run checks continuity afresh. There may be no
  break any more, for example if an unreadable blob has been restored. But the next run may also read from an archive that resumed past a
  hole. If the hole begins after the event that the run resumes from, continuity across it is an open question of
  [decision 0019](0019-event-fidelity-across-capture-and-the-hub.md) (Proposed), in its list of what stays open before acceptance.
- **Releasing `e1` could break the order across a restart.** If the next run releases Q's event at 10:03, the consumer gets it after `e1`.

## Decision

1. **Under *wait*, when a source's stream ends with an error,** the merge takes no more items from any source. Then, in this order, it:
   1. releases every event that it has received and that the release rule (MERGE-11) still allows, each with the mode changes and gap items
      that follow it;
   2. gives up the events that it still holds: this run never releases them;
   3. yields the mode changes and gap items that it has received and not yet yielded, each source's in their own order;
   4. ends with that source's error.
2. **A failed source still holds the others back.** The next run may receive an earlier event from it, so its end says nothing about time.
3. **When a source breaks a watermark** (MERGE-10), the merged stream ends in the same way, except that no event is released once the merge has
   found the break. Its earlier releases may already have relied on the broken promise. The item that broke it is never yielded.
4. **When the consumer cancels,** the merged stream yields nothing more: no waiting gap item, and no error, even one that it was about to
   give.
5. **If several sources fail,** the merged stream ends with the first failure that the merge receives, or finds in the case of a broken
   watermark. It does not report the others. Each partition's reader that ends with an error reports that in its own telemetry.
6. **[MERGE-17](../../spec/merge.md#items-of-the-merged-stream) states these rules,** and its open point closes. Decision 0031 stands: a gap
   item waits for as long as the merge goes on.

This record does not decide which failures end a partition's stream ([#27](https://github.com/pcshrosbree/spruit/issues/27)). Nor does it
decide what a group whose policy is to *carry on* does when a source fails, which is to be settled with that policy
([#23](https://github.com/pcshrosbree/spruit/issues/23)).

## Consequences

- **No invariant changes.** [Invariant 7](../design/invariants.md) says that a gap item waits while the event before it is held back. An event
  that the merge has given up is no longer held back: this run will never release it. So the gap item stops waiting, and the consumer
  receives it before the stream ends with the error, as the invariant requires. No later event of that partition can come before it,
  because none comes at all. The items of each partition that reach the consumer still do so in their own order. A consumer that cancels has
  stopped asking for items, a waiting gap item included.
- **The order of events stands.** As long as every source keeps its watermarks, the events released before a source's error are the first
  part of the one order that the merge rules fix.
- **A gap item at the end can name an event that the consumer never received,** as the bound it calls *after*. The same can be true of a mode
  change's reference. Neither moves a checkpoint.
- **The consumer can get the same gap item again in the next run,** in its place, or with other bounds. If a source fails on every run, it can
  come on every run.
- **How many events come before the error depends on timing:** on how much the merge had received. Two replays that fail can stop at different
  events.
- **The error waits for nothing but the consumer,** which has to keep asking for items to reach it.
- **A consumer that cancels may never learn of a waiting gap.** The partition's telemetry has already counted and logged it
  ([Telemetry](../design/telemetry.md#a-gap-that-a-merge-holds-back)).

## Alternatives considered

### Release every event received, then the error

Every item would keep its place, and the consumer could commit every event that the merge had received. But after a restart, an earlier
event could follow one that the consumer had already committed.

### The error carries the waiting gap items

The stream would never yield a gap item without the event before it. But a consumer that catches the error and restarts could easily miss
them, and invariant 7 would have to allow it.

### The error waits its turn

The merge would go on reading the other partitions until it had released every event that it had received from the failed one. The run could
get further. But while another partition is idle, the error could wait without limit, and the consumer would not be told that a partition
has failed.

### Stop at once, without releasing what is allowed

The consumer would reach the error in fewer requests, but would lose progress that needs no more reading.
