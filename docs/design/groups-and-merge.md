# Partition groups and merge

> **TL;DR:** A partition group is a configured set of partitions merged into one stream, ordered by enqueued time, source and sequence number. Watermarks decide only when an event is released, so a replay from blobs gives the same order as reading live. Each group also chooses what to do when one source stalls.

> **Status:** design; not implemented yet. The exact merge rules go into
> [`spec/`](../../spec/README.md) once the spikes have been run.

## Partition groups

A group is a named set of partition sources, configured explicitly. It yields one merged,
watermarked stream. It is the unit of assignment; the coordinator never assigns bare
partitions ([decision 0016](../decisions/0016-groups-are-the-unit-of-assignment.md)).

| Shape | Use |
| --- | --- |
| One group holding every partition | A single reader that sees everything in one order |
| Groups of one partition | The classic Event Processor pattern: scale-out with per-partition order |
| A few large groups | A fast engine such as Trill, where one service instance should take several partitions |

Grouping is configuration, not automatic balancing. If a query joins on a key, all events for
that key must land in the same group. Across several hubs, that depends on how producers choose
a hub for each event.

A group may span hubs, namespaces and subscriptions. It may also, once a second connector
exists, hold partitions from different brokers; see
[Other brokers](other-brokers.md#mixed-broker-groups).

## Merge

- K-way merge keyed on enqueued time, then source id, then sequence number
  ([invariant 11](invariants.md)).
- A *watermark* at time W is a promise that the partition will deliver no further event
  enqueued before W ([invariant 10](invariants.md)).
- An event is released only when every other source in the group has a buffered event with a
  greater key or a watermark at or past it.
- Idle partitions would stall the merge. In live mode, the watermark is derived from the hub's
  last-enqueued information. In archive mode, it is derived from the next blob, including empty
  ones.
- Read-ahead follows the merge frontier in time, under a global memory budget. The merge
  consumes from whichever partition is furthest behind, so buffering by bytes per partition
  wastes memory on partitions that are hours ahead ([invariant 13](invariants.md)).
- For Trill, an alternative is to skip this merge, send each partition's events to Trill with
  punctuations (Trill's progress markers), and let the engine merge. See
  [.NET and F#](dotnet.md#rx-and-trill).

Because watermarks decide only when an event is released and never its order, replaying a
group from blobs yields the same order as reading it live. Across hubs the order is still
deterministic, the same on every replay, but it may not match the real order of events,
because enqueued times come from different brokers' clocks ([invariant 12](invariants.md)).

Whether enqueued time is non-decreasing within one Event Hubs partition is still to be
confirmed. If it is not, the merge key needs a per-partition running maximum, the same remedy
the design already requires of brokers whose timestamps can go backwards (see
[Other brokers](other-brokers.md#mixed-broker-groups)).

## Stall policy

Each group needs an explicit stall policy. If one backend is unavailable, its watermark stops
and the merged stream waits. The choices are:

- **Wait.** Preserves order.
- **Carry on and emit a gap item**, the stream item that reports a break to the consumer
  ([invariant 7](invariants.md)). This gives up determinism for that stretch: a replay may give
  a different order.

## Checkpoints and coordination

A merged stream's checkpoint is a vector, one position per partition, committed together per
group. Assignment, fencing and checkpoint storage are in
[Coordination and checkpoints](coordination.md).
