# 0033. A group that carries on passes over a quiet partition, and moves its late events up

> *A group can be set to carry on when one of its partitions goes quiet. After a set time the merge passes over that partition. Before it releases
> an event without it, it tells the consumer so with a gap item. When the partition comes back, its events are delivered. An event that belongs before
> what the consumer already has gets a later release time, so that the stream never goes backwards within a run. A partition that has failed is not
> passed over: its error ends the merged stream under both policies. Invariants 7, 10 and 11 change.*

- **Status:** Superseded in part by [0095](0095-a-silent-partition-can-hide-that-another-has-failed.md) and [0103](0103-more-exact-rules-for-merging-partitions.md)
- **Date:** 2026-12-22
- **Deciders:** Peter Shrosbree
- **Issue:** [#23](https://github.com/pcshrosbree/spruit/issues/23)

## Context

A [partition group](../design/groups-and-merge.md) merges the streams of its partitions, and releases an event only when no other partition can
still yield an earlier one. A quiet partition therefore holds back the others. [Decision 0013](0013-mixed-broker-groups-through-connectors.md)
gives each group a stall policy for that: *wait*, or *carry on and emit a gap item*. It did not say when a group gives up waiting, or where the
quiet partition's events go when it comes back.

Suppose P and Q are merged, the group carries on, and P's id sorts before Q's. All times are merge times.

1. Q's last event was at 10:00, and then Q goes quiet. P goes on, and the merge has to hold P's events.
2. After the set time, the merge passes over Q. The consumer gets a gap item that names Q, and then P's events, up to one at 10:20.
3. Q comes back with `q1` (10:03) and `q2` (10:21). Then P yields its event at 10:22, and Q one at 10:23. All four arrive before the set time runs
   out again.

`q1` belongs before events that the consumer already has.

## Decision

1. **Every event of a merged stream has a release time, and the merged stream is ordered by it,** then by source id, then by sequence number. It is the
   event's merge time, unless the group has carried on through a stall of its partition. Then it is the earliest time, not before the merge time, that
   still keeps the stream in order. The event keeps its own merge time and enqueued time beside it.
2. **The events of a partition that comes back are delivered,** all of them, unless the stream ends first. In the example, `q1` gets the release time 10:20. It still waits until P's event at 10:22
   arrives, because P could yield another event at 10:20, and P's id sorts first. The consumer then gets `q1` and `q2`, and P's event at 10:22 once Q's event at 10:23 has arrived.
3. **How far an event is moved up.** When the merge receives the first event of a partition that it had passed over, it sets a lower limit for that
   partition's release times: the earliest time that puts the event after the last one released. That is the release time of the last event released, or a
   millisecond more if the partition's id sorts before that event's. The limit is never before a watermark that the merged stream has already yielded. No later event of
   the partition gets an earlier release time than the one before it, so a whole backlog can share one release time, in sequence-number order.
4. **When a partition is passed over.** The merge measures how long it has held an event without releasing one, on a clock that only runs forward. When
   that has lasted for the time set for the group, it passes over every partition that keeps the earliest held event from being released, and releases
   that event at once. The time stops, and is not lost, while the consumer is not asking for an item. Each release starts it again from zero. A partition
   that has never yielded anything can be passed over too. A full buffer never stops this: while the consumer is asking, the merge can always take the
   next item of a partition that holds the others back or has been passed over.
5. **What the consumer is told.** Right before that event, the merge yields one gap item for each partition that it passes over, with the reason
   `source-stalled`, the partition's last released event as *after* (or its checkpoint's event, or nothing), and no *before*. It says that the partition was
   passed over, not that events are missing. The gap items and the event are one step, which a late arrival does not change.
6. **When a partition comes back.** Its next event is the sign, and there is no other item. From then on it can hold the others back again, so a long backlog delays the
   events that come after it while it drains. If it goes quiet again, the time runs again, and there is a new gap item. While it is passed over, its own mode changes and gap items still come through.
7. **Watermarks.** A merged stream's watermark promises that no later event has an earlier *release time*. A partition that is passed over does not count in
   it. A single partition's watermark still promises merge times, and the merge still checks it against them, also while the partition is passed over.
8. **A partition that has failed is not passed over.** Its error ends the merged stream as [decision 0032](0032-how-a-merged-stream-ends.md) says, under both policies, even if the
   partition had been passed over before. In the last releases that 0032 allows, a partition that is still passed over does not hold the others back.
9. **Order is promised within a run.** After a restart, each partition resumes from its own checkpoint, with its own merge time, as
   [decision 0026](0026-merge-time-is-a-running-maximum.md) says. A checkpoint does not hold a release time.
10. **[Invariants 10 and 11](../design/invariants.md) change,** to say what points 1 and 7 say. Invariant 7 now says that it is under *wait* that an idle partition
    can hold up a gap item without limit, which supersedes the wording in point 2 of [decision 0031](0031-a-gap-item-waits-in-its-place.md). This record also supersedes point 5 of decision 0026 in part: a merged stream's key and watermark use the release time. Its definition of the merge time, and
    what a checkpoint holds, stand.
11. **[MERGE-20](../../spec/merge.md#stall-policy) states these rules,** and its open point closes.

The length of the time, whether it has a default, and its name are left open, for stage 4 ([#31](https://github.com/pcshrosbree/spruit/issues/31)). It is a setting of the group,
not one of the reader's switching settings ([#28](https://github.com/pcshrosbree/spruit/issues/28)). What a watermark item does for a partition that is passed over is left open
until partitions yield them (#31).

## Consequences

- **A quiet or unused partition no longer stops a group that carries on.** That holds during an outage too, while a reader keeps trying. How long it
  tries is [#106](https://github.com/pcshrosbree/spruit/issues/106)'s: this policy helps only until the reader gives up.
- **A stall by itself loses no event, and a run never goes backwards.**
- **The set time limits how long the stream stands still, not how long one event waits.** A partition that comes back with a long backlog, or yields old events one at
  a time, can hold back another partition's event for much longer, while its own are released.
- **A moved event can land in a later window** for a consumer that counts by release time, and a long backlog with it. The consumer can see that it was moved, because its own
  merge time is earlier.
- **A consumer that counts by merge time must not take a merged stream's watermark to mean that a window is complete.** After a stall, an event with an
  earlier merge time can still come.
- **Under *wait*, nothing changes.** Every release time is the merge time.
- **How far an event is moved depends on timing.** Two runs over the same events can give it different release times, and a different order. Invariant 11 already
  excepted a group that carries on through a stall.
- **After a restart, an event can come that is older than what an earlier run delivered.** An event that is delivered again can have another release time, so a consumer that skips
  repeats has to compare positions, not times.
- **One failed partition still ends the merged stream of its whole group.** Passing over it could be added later as a third policy.
- An adapter that passes a merged stream's watermarks to an engine has to give the engine release times as the times of the events.

## Alternatives considered

### Deliver late events as they are

Nothing about an event would change. But the stream would go backwards, and its watermark could not pass the earliest event that the quiet partition might still
deliver, so an engine that waits for watermarks would get no further for carrying on.

### Skip late events, and report them

The stream would stay in order with no special rule. But events that could be read would not be delivered.

### Raise the merge time itself

It would need no new field in the stream. But a checkpoint holds the merge time, and a partition's own watermarks are checked against it. The original would have
to be kept for both, or a raised one could hide a broken watermark and carry one run's stall into the next.

### Leave *carry on* out of the first version

Nothing would have to be built for it. But until a quiet partition can prove how far it has got (#31), a group with an unused partition releases no events under
*wait*.

### Pass over a failed partition

One broken partition would not stop the others. But a consumer that ignores gap items could run for weeks without it, while its events expire from the hub.
