# Coordination and checkpoints

> *The coordinator assigns whole partition groups, not single partitions, to service instances. A fencing token stops a stale owner writing checkpoints. In live mode, the broker also disconnects the stale owner's AMQP receiver. Checkpoints are stored per partition and committed per group in one conditional write.*

> **Status:** design; not implemented yet.

Spruit's coordinator replaces the Event Hubs Event Processor. It assigns
[partition groups](groups-and-merge.md#partition-groups) to service instances and stores the
groups' checkpoints.

## Coordinator

- Assigns groups to service instances across the whole configured set of namespaces and hubs,
  not per hub ([decision 0016](../decisions/0016-groups-are-the-unit-of-assignment.md)).
- Back ends: blob leases with ETag conditions, static assignment, and later a Kubernetes lease.
  The proposed packages for the blob back end are `Spruit.Coordination.Blobs` and
  `spruit-coord-blobs`; see [Architecture](architecture.md#proposed-packages).
- Rebalancing is sticky, so groups do not bounce between instances when membership changes.
- Every ownership grant carries a *fencing token*. Checkpoint writes are conditional on it, so
  a stale owner cannot write a checkpoint.
- In live mode, the reader receives events from the hub over AMQP. It uses the fencing token as
  the AMQP receiver epoch, so the broker disconnects a stale owner's receiver.
- With an epoch, the receiver is exclusive in its consumer group. There it disconnects the
  partition's non-exclusive receivers, and any exclusive one with a lower epoch, whoever runs them.
  One with a higher epoch can keep it out. So a program with a coordinator has to name the consumer
  group, unless it reads [files only](../decisions/0053-which-source-a-read-uses.md); there is no default. All its instances use the same one, because an epoch counts only
  within one group ([decision 0052](../decisions/0052-the-consumer-group-of-a-live-read.md)).
- In files mode, the reader reads Capture blobs. The broker cannot stop a stale owner reading
  blobs, so the coordinator must enforce ownership for blob reads. The two modes are described in
  [The per-partition reader](reader.md#states).

For comparison, the Event Processor keeps one ownership record per partition, scoped to one
namespace, hub and consumer group, and uses the receiver epoch for exclusivity on the wire
(see [Platform facts](platform-facts.md)). Spruit's coordinator works across namespaces and
hubs, and covers blob reads as well as AMQP reads, with different guarantees. Checkpoint writes
are fenced by the store's conditional writes, and a live receiver by its epoch. For blob reads
there is no broker-side guard
([decision 0016](../decisions/0016-groups-are-the-unit-of-assignment.md)): the reader stops when
it learns it has lost ownership, but a stale owner that has not yet learned it can go on reading
blobs for a while. Its checkpoint writes are rejected, so those reads cannot advance the group's
position.

The ownership and fencing protocol is small enough to model, for example in TLA+, before it is
coded. See [Testing strategy](testing-strategy.md#models).

## Checkpoints

- For each Event Hubs partition that has given an event, the checkpoint stores the sequence number, offset and enqueued
  time of the last event given, and its merge time, which a resume seeds the running maximum
  from ([decision 0026](../decisions/0026-merge-time-is-a-running-maximum.md)). The sequence
  number is the position. The offset and enqueued time let a resumed reader check that the event
  it finds there is the checkpointed one ([decision 0029](../decisions/0029-positions-are-opaque-and-both-seam-checks-compare-three-fields.md)).
  The core knows the position, the time and the merge time. The offset is the connector's own data: the
  core stores it with the position and hands it back unread ([EVENT-18](../../spec/event-model.md#the-cores-event)).
- All of a group's partition checkpoints are committed together in one conditional write. A
  merged stream's checkpoint is a vector, one entry per partition.
- Because storage is per partition, a partition keeps its entry when it moves to another
  group.
- A partition that has given no event yet has an entry too, without a merge time ([decision 0066](../decisions/0066-a-checkpoint-can-hold-a-start.md)): the event that the read
  began after, the first event that the reader has found, or a start to make again. A restart looks for an event that the entry names. A start that is
  made again can find another first event.
- A checkpoint also says what kind of read it came from. One from the read of a single Capture
  file in memory is refused when a partition's read starts, and when Spruit writes a checkpoint
  ([decision 0039](../decisions/0039-a-capture-file-in-memory-and-no-channels-in-the-api.md)).
- Existing Event Processor checkpoints hold an offset and a sequence number per partition, but
  no enqueued time. Importing them as a migration path needs that time from somewhere, such as
  the event itself, read again from Capture or the hub; how is not yet specified.

What a program learns from a save, and what a save that is refused or not known to be stored does to
the rest of its work, is in [decision 0058](../decisions/0058-a-run-and-how-it-saves-stops-and-fails.md).

The record behind these rules is
[decision 0017](../decisions/0017-checkpoints-per-partition-committed-per-group.md).

For an Event Hubs partition, the position is the sequence number of the last event delivered
([invariant 2](invariants.md)). The position does not record which source the event came from,
so a checkpoint taken in files mode can be used in live mode and the other way round, and also after the program has added
a Capture location to the hub's settings or taken it out ([decision 0063](../decisions/0063-a-hub-without-capture.md)). The checks of a resume are the same. If Capture was switched off and on again
after the checkpoint, the files can have a hole there. A read that goes on in the files and reaches the next one with events yields a gap item there
([decision 0071](../decisions/0071-a-step-between-two-files-is-a-possible-gap.md)).
Delivery is at least once from the last stored checkpoint, within one history of the partition and with the limits that [invariants 7 and 14](invariants.md) name.

When groups mix brokers, the vector holds entries of different kinds, each tagged with its
connector. See [Other brokers](other-brokers.md#mixed-broker-groups).
