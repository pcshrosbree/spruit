# Partition groups and merge

> *A partition group is a configured set of partitions merged into one stream, ordered by merge time (the greatest enqueued time so far), source and sequence number. Unless the group carries on through a stall, watermarks decide only when an event is released, never its order. Each group is configured either to wait for a stalled source or to carry on and report a gap. A replay from blobs from the same checkpoints gives the same order as reading live, unless the group carried on through a stall, when a late event can be ordered by a later release time.*

> **Status:** design; not implemented yet. The exact merge rules are in
> [the specification](../../spec/merge.md), with golden merge cases; the points that wait on the
> spikes, early experiments against the real service, are marked open there.

## Partition groups

A group is a named set of partition sources ([invariant 1](invariants.md)), configured explicitly.
It yields one merged stream that carries [watermarks](#merge). It is the unit of assignment; the
coordinator never assigns bare partitions
([decision 0016](../decisions/0016-groups-are-the-unit-of-assignment.md)).

| Shape | Use |
| --- | --- |
| One group holding every partition | A single reader that sees everything in one order |
| Groups of one partition | The classic Event Processor pattern: scale-out with per-partition order |
| A few large groups | A fast engine such as Trill, where one service instance should take several partitions |

Grouping is configuration, not automatic balancing. If a query joins on a key, all events for
that key must land in the same group. Across several hubs, that depends on how producers choose
a hub for each event.

A group may span hubs, namespaces and subscriptions. Once a second connector exists, a group
may also hold partitions from different brokers; see
[Other brokers](other-brokers.md#mixed-broker-groups).

## Merge

- A k-way merge orders events by a three-part key: merge time, then source id, then
  sequence number
  ([invariant 11](invariants.md)). The merge time is the running maximum below. In a group that
  carries on through a stall, a *release time* takes its place, there and in the release rule below, and
  a partition that has been passed over does not hold the others back (see [Stall policy](#stall-policy)).
- A *watermark* at time W is a promise that the partition will deliver no further event whose
  merge time is before W ([invariant 10](invariants.md)).
- An event is released only when no other source in the group can still deliver an event with
  a smaller key. Each source delivers its events in key order, since merge times never go
  backwards, so this holds for a source when its next unreleased event has a greater key, or,
  when it holds none, when its watermark rules out a smaller key: a watermark later than the
  event's merge time, or equal to it when that source's id sorts after the event's source id. A
  watermark equal to the merge time still allows an event at that same time, which would sort
  first if its source id were smaller.
- Idle partitions would stall the merge, so a watermark must be able to advance without a new
  event. It may advance only to a time that is a lower bound of every event the partition can
  still deliver. Evidence of progress is not enough: the hub's last enqueued event can be ahead
  of events the reader has not read yet. Which signals give such a bound is an open question
  for the specification:
  - In live mode, a reader that has delivered the hub's last enqueued event has a bound only up
    to that event's merge time. Advancing past it, so that an idle partition does
    not hold the group back, needs a bound from the hub's clock that is not yet established.
  - In files mode, a blob's name, or an empty blob, bounds the events still to come only if
    spike A in the [roadmap](../../ROADMAP.md) confirms how Capture names and fills blobs, and
    only once every earlier blob has been read.

  Until a bound is established, an idle partition's watermark stops advancing, and the group's
  [stall policy](#stall-policy) decides what the merged stream does.
- Read-ahead follows the merge frontier in time, under a global memory budget. The merge
  consumes from whichever partition is furthest behind, so buffering by bytes per partition
  wastes memory on partitions that are hours ahead ([invariant 13](invariants.md)).
- When the merge receives a partition's error, it takes nothing more from any partition. If it has already decided to pass over a silent partition, it first finishes that step: the gap items for it, and one event.
  Then it yields the mode changes and gap items that are due, and releases the events
  it still may, each with the mode changes and gap items behind it. It gives up the other events
  it holds, and no checkpoint passes them. Then it yields the mode changes and gap items that are
  left, and ends with the error
  ([decision 0032](../decisions/0032-how-a-merged-stream-ends.md),
  [decision 0095](../decisions/0095-a-silent-partition-can-hide-that-another-has-failed.md)).
- If a partition breaks a promise about its times, the merge finishes such a step too. Then it gives up every event that it still holds, yields the mode changes and gap items that it has received, and ends with the error ([decision 0103](../decisions/0103-more-exact-rules-for-merging-partitions.md)).
- For Trill, an alternative is to skip this merge, send each partition's events to Trill with
  punctuations (Trill's progress markers), and let the engine merge. See
  [.NET and F#](dotnet.md#rx-and-trill).

Unless the group carried on through a stall (see [Stall policy](#stall-policy)), watermarks decide
only when an event is released, never its order. So the order is deterministic: the same on
every replay from the same checkpoints (their positions and merge times) over the same events, and
replaying a group from blobs yields the same order as reading it live, across hubs too. A replay
from other checkpoints can differ, because a merge time depends on the events before it. Across hubs, though, enqueued times come from different brokers' clocks, so the order
may not match the real order of events ([invariant 12](invariants.md)).

The merge time is a per-partition running maximum: the greatest enqueued time seen so far in
that partition ([decision 0026](../decisions/0026-merge-time-is-a-running-maximum.md)). Where
enqueued times never go backwards, it is the enqueued time itself; none has been seen to go
backwards within an Event Hubs partition, but nothing rules it out, for example after a forced
promotion. A checkpoint keeps the merge time of the last event released, so a resumed run orders the events after it as an
unbroken run would, as long as it reads the same events and the group does not carry on through a
stall. The design requires the same of any broker whose timestamps can go backwards (see
[Other brokers](other-brokers.md#mixed-broker-groups)).

## Stall policy

Each group needs an explicit stall policy. If one backend is unavailable, its watermark stops
advancing, and the merged stream waits unless the policy is to carry on. The choices are:

- **Wait.** Preserves order. A gap item behind an event that is held back waits with it
  ([decision 0031](../decisions/0031-a-gap-item-waits-in-its-place.md)). While a silent partition holds the group, the merged stream may also not say that another partition
  has failed: with a full memory, the merge may not receive the error for as long as that lasts. The wait itself loses no event, and the failed partition's own telemetry
  reports it as soon as its reader knows it. A program that has to hear of every failure listens for each partition's `reader.ended` entry with the outcome `failed` ([decision 0095](../decisions/0095-a-silent-partition-can-hide-that-another-has-failed.md)).
- **Carry on and emit a gap item.** When the merge has held events for a set time without releasing any, it
  passes over every partition that keeps the earliest of them from being released, and releases that
  event. Right before the event it yields a gap item for each of them, which here says that the partition was passed over, not that events are
  missing. When a partition comes back, its events are
  delivered. One that belongs before what the consumer already has gets a later *release time*, which
  keeps the stream in order, and keeps its own merge time beside it
  ([decision 0033](../decisions/0033-a-group-that-carries-on.md)). This gives up determinism for that
  stretch: a replay may give a different order.

Under both policies, the first failure of a partition that the merge receives ends the merged stream: its error, or a broken promise about its times ([decision 0103](../decisions/0103-more-exact-rules-for-merging-partitions.md)).

## Checkpoints and coordination

A merged stream's checkpoint is a vector, one entry per partition, committed together per
group. A partition that has given no event yet has an entry too ([decision 0066](../decisions/0066-a-checkpoint-can-hold-a-start.md)). Assignment, fencing and checkpoint storage are in
[Coordination and checkpoints](coordination.md).
