# 0026. The merge orders by a running maximum of the enqueued time

> *A merged stream orders events by their *merge time*: the greatest enqueued time among the
> event and the events before it in its partition. Where enqueued times never go backwards, it is the
> event's own enqueued time, and the order of events is unchanged. Invariants 10 and 11 now say "merge
> time". A checkpoint gains a fourth field, the merge time, so that a run resumed from it orders the events
> after it as an unbroken run would, as long as it reads the same events and its group does not carry on
> through a stall. This supersedes the first point of decision 0017 in part.*

- **Status:** Superseded in part by [0033](0033-a-group-that-carries-on.md)
- **Date:** 2026-12-21
- **Deciders:** Peter Shrosbree
- **Issue:** [#61](https://github.com/pcshrosbree/spruit/issues/61)

## Context

Before this record, [invariant 11](../design/invariants.md) ordered a merged stream by enqueued time, then
source id, then sequence number, and [invariant 10](../design/invariants.md) stated a watermark in enqueued
time. [Decision 0013](0013-mixed-broker-groups-through-connectors.md) asks each connector for a merge time that
never goes backwards: the broker's append time where the broker provides one, otherwise a running maximum of
its timestamps. For Event Hubs the append time is the enqueued time, and the design assumed it never goes
backwards within a partition.

Nothing guarantees that. A forced geo-replication promotion moves a partition to another broker's clock
([#15](https://github.com/pcshrosbree/spruit/issues/15)). If an enqueued time steps backwards, ordering by it
can release an event too early. Suppose partition A has yielded a watermark at 100, so the merge releases
partition B's event at 98. A's next event then arrives with time 95. It breaks A's watermark, and it sorts
before an event already released.

Spike C ([#12](https://github.com/pcshrosbree/spruit/issues/12)) counted backward steps in events already read
between 17 and 20 December 2026: about 120,900 Capture events in 110 partitions, and 759 live events in nine
groups. One of those groups, 96 events, could not be tied to a hub and partition. Within each group, compared
in sequence-number order, no enqueued time was earlier than the one before it: for Capture in milliseconds and
in whole seconds, and for live at the precision recorded. 92 of the Capture partitions held a single event, so
they gave no comparison. The count records no forced promotion; testing one needs a Premium namespace with
geo-replication ([roadmap](../../ROADMAP.md)). The count shows that no step was seen within each source; it does not
show that a step cannot happen.

A running maximum avoids the fault without depending on that. If it is to survive a restart, though, a
checkpoint must keep it. Take one partition whose events have enqueued times 7, 5 and 6. An unbroken run
gives them merge times 7, 7 and 7. A run resumed from a checkpoint at the second event knows only that event's
own time, 5, so it gives the third event 6, and the third event sorts before the second. A consumer that skips
replayed events by their merge key would then skip an event it has never seen.

## Decision

1. **The merge time of an event is the running maximum of its partition's enqueued times.** Take the events a
   partition's stream admits, in sequence-number order, after the start position, the continuity checks and
   the dropping of duplicates; an event the reader only examined, such as one read while seeking or an
   overlap candidate it discarded, does not count. Then `merge_time(e[0])` is `enqueued_time(e[0])` on a
   fresh run, or the greater of the checkpoint's merge time and `enqueued_time(e[0])` on a resume (point 3),
   and `merge_time(e[i]) = max(merge_time(e[i-1]), enqueued_time(e[i]))`. The maximum runs on across mode
   changes and gap items. Only events count; a watermark never raises it.
2. **The enqueued time is the one the event model gives,** as whole milliseconds, the same from both origins.
   Proposed [decision 0019](0019-event-fidelity-across-capture-and-the-hub.md), point 2, takes it from
   `x-opt-enqueued-time`. How a time of finer precision is converted to milliseconds, what the reader does
   when a record lacks the field, and what it does when the two origins give different times for one event
   are the event model's to say ([#16](https://github.com/pcshrosbree/spruit/issues/16)). The running maximum
   and the golden data use the value it gives.
3. **A checkpoint holds a fourth field: the merge time of the checkpointed event,** the event the group last
   committed, not the latest event read ahead. A resume seeds the running maximum from it. The event's own
   enqueued time stays in the checkpoint, beside its sequence number and offset, because the overlap check of
   invariant 4 compares the event itself. This supersedes in part the first point of
   [decision 0017](0017-checkpoints-per-partition-committed-per-group.md), which lists three fields. Its other
   points stand.
4. **A checkpoint without a merge time:**
   - **One written before this record** seeds the maximum from its enqueued time. That gives the original merge
     times when the checkpointed event's enqueued time was the greatest so far, which holds unless an earlier
     event was enqueued later.
   - **One imported from the Event Hubs SDK's processor** has no enqueued time either, so the maximum starts at
     the first event admitted after the resume. That gives the original merge times when that event's
     enqueued time is at least the maximum the original run had reached. How such a resume meets invariant
     4's check, which needs the enqueued time, is [#31](https://github.com/pcshrosbree/spruit/issues/31)'s,
     not this record's.
   - In both cases, a checkpoint written later keeps the maximum the resumed run reached, which can differ
     from the original run's.
5. **Invariants 10 and 11 say "merge time".** The merge key is the merge time, then the source id, then the
   sequence number, and a watermark promises that no later event has an earlier merge time.
   [The invariants page](../design/invariants.md) defines the term and links here. A watermark is still only a
   proven lower bound: a running maximum does not justify one above the evidence.
6. **For Event Hubs, the connector supplies this running maximum as the monotone merge time** that decision
   0013 requires. The enqueued time is the broker's append time, but nothing shows that it never goes
   backwards, so 0013's running maximum applies. Decision 0013 itself is unchanged; another connector applies
   the same reading where its broker's append time can go backwards.
7. **Every event carries its merge time** in the specification's canonical form for golden data, beside its
   enqueued time, which stays the event's own. A merge time depends on the events before it, so a golden case
   that starts mid-partition states its seed.

## Consequences

- **The order of events is unchanged where enqueued times never go backwards,** which is every partition
  measured so far. The checkpoint and the golden data still gain their field there.
- **A backward step no longer releases an event out of the merge's order.** The merged stream keeps each
  partition's own order through such a step, and a watermark keeps its promise if it was a proven lower bound.
- **A resumed run orders the events after its checkpoint as an unbroken run would,** from a checkpoint
  written under this record, as long as it reads the same events and its group does not carry on through a
  stall.
- **The replay promise is for the same start.** The merge gives the same order on every replay of a group from
  the same checkpoints, with their positions and merge times, over the same events, unless the group carries on through a stall;
  events delivered again after a restart come in that order too (invariant 14). A run from another start
  position, or one where a gap item stands for events another run read, can reach a different maximum, and so a
  different order. A partition with no committed position has no seed to replay from: how a resume finds
  its start is the checkpoint specification's to say ([#31](https://github.com/pcshrosbree/spruit/issues/31)).
- **Each checkpoint stores one more time per partition.**
- **Proposed decision 0019, point 13,** says the merge key is the enqueued time. It is reworded to say "merge
  time" before that record is accepted; the seam check keeps comparing the event's own enqueued time.

## Alternatives considered

### Raw enqueued time until a backward step is seen

It matched the invariants as they stood and needed no record. It was not chosen because a step would break the
merge before the record that handles it could be written, and the count records no forced promotion, a known
cause of a clock change.

### A running maximum with no checkpoint field

It fixes the order within a run, at no storage cost. It was not chosen because a resumed run could order events
differently from an unbroken one, as the context shows. The field is cheap before any reader or checkpoint store
exists, and expensive to add after.

### Mark the running maximum provisional, with no record until a step is seen

It defers the paperwork. It was not chosen because it works around two invariants without a record, which the
project's rules do not allow.

## References

- [Decision 0013](0013-mixed-broker-groups-through-connectors.md): each connector supplies a merge time that
  never goes backwards.
- [Decision 0017](0017-checkpoints-per-partition-committed-per-group.md): the checkpoint fields, superseded in
  part by point 3.
- [Decision 0019](0019-event-fidelity-across-capture-and-the-hub.md) (Proposed): point 2 names the enqueued time,
  point 13 the merge key.
- The specification's merge rules, still to be written under [#61](https://github.com/pcshrosbree/spruit/issues/61),
  will apply this record.
