# 0028. What sequence numbers may be used for

> *Sequence numbers increase within a partition but may have holes. Spruit uses them as positions and compares them by order or
> equality. It never uses the size of a jump between two of them to count events or to decide continuity, or for anything else
> that changes what the reader does; a jump's size may only inform a warning or telemetry, where an invariant or an accepted
> record says so. Invariant 3 is reworded to match. Its old last sentence, "for ordering and de-duplication only", contradicted
> other invariants.*

- **Status:** Superseded in part by [0071](0071-a-step-between-two-files-is-a-possible-gap.md), [0076](0076-a-resume-when-the-checkpoints-file-cannot-be-read.md) and [0163](0163-events-that-the-hub-removes-under-a-live-read.md)
- **Date:** 2026-12-21
- **Deciders:** Peter Shrosbree
- **Issue:** [#25](https://github.com/pcshrosbree/spruit/issues/25)

## Context

Before this record, [invariant 3](../design/invariants.md) ended: "Use sequence numbers for ordering and de-duplication only."
The design uses them for more:

| Use | Where | What it does with the numbers |
| --- | --- | --- |
| Positions and checkpoints | Invariant 2; [decision 0017](0017-checkpoints-per-partition-committed-per-group.md) | Marks the last delivered event, and resumes after the last committed one |
| The seam checks | Invariants 4 and 5 | Opens a receiver at a number or finds a blob that holds it, and compares it, with the offset and enqueued time |
| Seeking and the index | [The reader](../design/reader.md#seeking) | Stores the first number of each blob that holds an event, and searches by it |
| Starts and gap items | [Stream items](../../spec/stream-items.md), ITEM-16, ITEM-18 and ITEM-19 | Compares a requested number with the earliest one either origin holds, and reports the bounds of a gap |
| A stalled live link | [The reader](../design/reader.md#switching-policy) | Asks whether Capture, or the hub, holds a later event than the last one delivered |
| A stalled archive | [Decision 0019](0019-event-fidelity-across-capture-and-the-hub.md) (Proposed), point 15 | Asks whether the hub holds a later event than the archive |
| A jump between blobs | Invariant 6 | Warns when the difference between two numbers is above a threshold |

All of these except the last depend on the numbers themselves or on their order, which holes do not affect. Only the warning
depends on the *size* of a jump, and holes make that unreliable: a large jump can be a hole with nothing lost, and a small one can
hide a lost event.

The sentence before the old one already says that numbers need not be consecutive. That, and not the word "only", is the rule the
design needs.

## Decision

1. **Invariant 3 reads:**

   > **Sequence numbers increase within a partition but may have holes.** Never require `last + 1`. Use sequence numbers as
   > positions, and compare them by order or equality. Never use the size of a jump to count events, to decide continuity or to
   > change what the reader does. It may only inform a warning or telemetry, where an invariant or an accepted decision record
   > allows that ([decision 0028](../decisions/0028-what-sequence-numbers-may-be-used-for.md)).

2. **Whether one number is later than another may change what the reader does. How much later may not.** The first is a question of
   order: it shows, for example, that the hub is ahead of the archive, which is one of the conditions for calling an archive
   stalled. The second never causes or prevents a switch, a gap item or an error.
3. **Invariant 6's warning is an allowed use of a jump's size,** and stays as it is. How the reader establishes continuity when a
   blob may be missing is still open ([#21](https://github.com/pcshrosbree/spruit/issues/21)).
4. **Lag in telemetry is another** ([#35](https://github.com/pcshrosbree/spruit/issues/35)). Beside the age of the last event it
   delivered, the reader may report how far the hub's last reported sequence number is ahead of that event's, within one
   partition. Its documentation must say that this is not a count of events, that the hub's answer may be out of date, and that
   zero does not show that the reader has caught up.

## Consequences

- Invariant 3 no longer contradicts invariants 2, 4, 5 and 6. This record changes none of them.
- Using the size of a jump in a new way needs a decision record.
- **The lag settings of [#28](https://github.com/pcshrosbree/spruit/issues/28) are times:** the lag a consumer accepts, the threshold for
  returning to the archive, and any margin that stops the reader switching back and forth. A user can set "15 minutes behind", and
  cannot set "100,000 events behind". On a very busy hub, a few minutes can be a great many events, and no setting limits that
  directly.
- After a forced promotion, one number may name a different event. That is why the seam checks also compare the offset and the
  enqueued time. Whether the three always tell the events apart is open
  ([#15](https://github.com/pcshrosbree/spruit/issues/15)).

## Alternatives considered

### Keep the sentence, and explain it in a record

The page would still say "only" where its own rules do more. Someone who reads only the invariants would be misled.

### Delete the sentence

This removes the contradiction and keeps the warning about consecutive numbers. It leaves readers to work out for themselves
whether the size of a jump may count events or decide continuity.

### Let the size of a jump influence switching

A reader far behind by number could return to the archive sooner, while the seam checks still decided continuity. But where numbers
are sparse, as on a compacted hub, the same distance can stand for a single waiting event, and the reader would switch for nothing.
