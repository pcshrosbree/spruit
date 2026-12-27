# 0029. Positions are opaque but ordered, and both seam checks compare the same three fields

> *Invariant 2 now gives the general rule of decision 0013: each connector defines its positions, and the core can order them within a
> partition without interpreting them. For Event Hubs a position is a sequence number. Invariant 5 now names the fields its check
> compares: the sequence number, offset and enqueued time, the same three as invariant 4. Neither change alters what the specification
> requires.*

- **Status:** Superseded in part by [0076](0076-a-resume-when-the-checkpoints-file-cannot-be-read.md) and [0098](0098-when-only-the-offset-differs.md)
- **Date:** 2026-12-21
- **Deciders:** Peter Shrosbree
- **Issue:** [#24](https://github.com/pcshrosbree/spruit/issues/24), [#26](https://github.com/pcshrosbree/spruit/issues/26)

## Context

Before this record, two [invariants](../design/invariants.md) said less than the records and rules beside them.

- **Invariant 2** defined a position as a sequence number, which holds for Event Hubs.
  [Decision 0013](0013-mixed-broker-groups-through-connectors.md) gives the general rule: the core treats a position as opaque but
  ordered, because its type differs between brokers.
- **Invariant 5** said to confirm that the last delivered event is in a blob, but not how. The specification's
  [ITEM-18](../../spec/stream-items.md#gap-items) compares the sequence number, offset and enqueued time in both directions, as
  invariant 4 does in one.

A sequence number alone may not identify an event: after a forced geo-replication promotion it may name a different one
([#15](https://github.com/pcshrosbree/spruit/issues/15)).

In all 57 events compared so far, the offset and the enqueued time in milliseconds were the same in Capture and live:
[spike A](../../spikes/results/spike-a.md#sent-live-and-capture) compared 56 and
[spike C](../../spikes/results/spike-c.md#a-start-at-a-position-the-hub-no-longer-keeps) one more, on two partitions of one Standard
namespace, with one client. That is a small sample, and none of it follows a promotion.

## Decision

1. **Invariant 2 reads:**

   > **Position.** A position marks the last event delivered from a partition. Its connector defines its type and order; the core can order
   > the positions of one partition without interpreting them. For Event Hubs it is the event's sequence number. It does not record whether
   > the event came from a Capture blob or from the hub over AMQP, so the same checkpoint works with either.

2. **A checkpoint holds more than the position.** For an Event Hubs partition,
   [decision 0017](0017-checkpoints-per-partition-committed-per-group.md) and
   [decision 0026](0026-merge-time-is-a-running-maximum.md) list the fields. The offset and enqueued time let a resumed reader check that
   the event found at the position is the committed one. The merge time seeds the running maximum. This record adds no field.
3. **Invariant 5 reads:**

   > **The same rule in reverse, from AMQP to blob.** When falling back from AMQP to blob, find the last delivered event in that
   > partition's blobs: a record whose sequence number, offset and enqueued time all match it. Then continue from the next record.

4. **Each check is within one partition,** in both directions. A sequence number says nothing about another partition's events.
5. **The check compares the values that the event model gives,** in both directions
   ([#16](https://github.com/pcshrosbree/spruit/issues/16)). The enqueued time is compared in whole milliseconds
   ([decision 0026](0026-merge-time-is-a-running-maximum.md), point 2), not as Capture's `EnqueuedTimeUtc` text, which had whole
   seconds in the files seen. If the sequence number matches and the offset or enqueued time then differs,
   the reader reports a gap, as ITEM-18 says, even if nothing was lost.
6. **Everything else about the check stays with the specification:** what counts as a failed check, an archive that only trails, a
   resume, and what the reader does next.

## Consequences

- The invariants agree with decision 0013 and with the specification, neither of which changes.
- [Coordination and checkpoints](../design/coordination.md#checkpoints) gains the reason for each field.
- If the offset or time ever differs between the origins with nothing wrong, the consumer gets a gap item that it did not need. The cause is
  looked for in the event model first (#16). If a difference remains, both seam checks are looked at again.
- The seam rules, when [#18](https://github.com/pcshrosbree/spruit/issues/18) completes them, keep these three fields.
- Three equal fields are not shown to prove identity after a forced promotion. Without a documented basis for relying on them,
  [#15](https://github.com/pcshrosbree/spruit/issues/15) calls for a gap after a promotion.
- A checkpoint imported from the Event Hubs SDK's processor has no enqueued time. How its first check is made is
  [#31](https://github.com/pcshrosbree/spruit/issues/31)'s.

## Alternatives considered

### Refer from invariant 5 to invariant 4

It keeps the list of fields in one place. It was not chosen because invariants are cited one at a time, and each should be clear alone.

### Compare the sequence number alone

Within one partition, and with no forced promotion, nothing seen so far shows the sequence number to be insufficient. It would be a simpler
check, and it could not report a gap because another field differs harmlessly.

The offset and enqueued time guard against one foreseen danger: that after a forced promotion the same number names a different event. Whether
that happens, and whether the two fields would show it, is not known ([#15](https://github.com/pcshrosbree/spruit/issues/15)). They were kept
because a check of the number alone would certainly miss such an event, and because in the 57 events compared neither field would have
caused a needless gap item.

Two results would reopen this:

- **The fields turn out to differ when nothing is wrong,** in a wider comparison such as
  [spike C](https://github.com/pcshrosbree/spruit/issues/12) could make. They would then cost
  needless gap items. A difference in the enqueued time would also have to be settled for the
  merge, which orders by the running maximum of that time within each partition.
- **The promotion question is settled another way** (#15): a documented promise that a number is never reused, or a rule that the reader
  always reports a gap after a promotion, together with a dependable way to notice one. The two fields would then guard against nothing known.

### Compare the sequence number and one other field

It would miss a different event that shows only in the field left out, and nothing yet says which of the two is the safer one to drop.
