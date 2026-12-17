# Coordination and checkpoints

> **Status:** design; not implemented yet.

Spruit's coordinator replaces the Event Hubs Event Processor. It assigns
[partition groups](groups-and-merge.md#partition-groups) to service instances and stores their
checkpoints.

## Coordinator

- Assigns all configured groups to service instances together, across namespaces and hubs, not
  per hub ([decision 0016](../decisions/0016-groups-are-the-unit-of-assignment.md)).
- Back ends: blob leases with ETag conditions, static assignment, and later a Kubernetes lease.
  The proposed packages for the blob back end are `Spruit.Coordination.Blobs` and
  `spruit-coord-blobs`; see [Architecture](architecture.md#proposed-packages).
- Rebalancing is sticky, so groups do not bounce between instances when membership changes.
- Every ownership grant carries a *fencing token*. Checkpoint writes are conditional on it, so
  a stale owner cannot write a checkpoint.
- In live mode, when the reader receives from the hub over AMQP, the same token is used as the
  AMQP receiver epoch, so the broker disconnects a stale owner.
- In archive mode, when the reader reads Capture blobs, there is no broker-side guard, which is
  why the coordinator must fence. The two modes are described in
  [The per-partition reader](reader.md#states).

For comparison, the Event Processor keeps one ownership record per partition, scoped to one
namespace, hub and consumer group, and uses the receiver epoch for exclusivity on the wire
(see [Platform facts](platform-facts.md)). Spruit's coordinator works across namespaces and
hubs, and it fences blob reads as well as AMQP reads.

The ownership and fencing protocol is small enough to model, for example in TLA+ (a formal
specification language), before it is coded. See [Testing strategy](testing-strategy.md#models).

## Checkpoints

- Stored per partition: sequence number, offset and enqueued time.
- Committed together per group in one conditional write. A merged stream's checkpoint is a
  vector, one position per partition.
- Because storage is per partition, regrouping never loses position.
- Existing Event Processor checkpoints hold an offset and a sequence number per partition, so
  they can be imported as a migration path.

The record behind these rules is
[decision 0017](../decisions/0017-checkpoints-per-partition-committed-per-group.md).

For an Event Hubs partition, the position is the sequence number of the last event delivered
([invariant 2](invariants.md)). It does not say which source the event came from, so a
checkpoint taken in archive mode resumes correctly in live mode and the other way round.
Delivery is at-least-once from the last checkpoint ([invariant 14](invariants.md)).

When groups mix brokers, the vector holds positions of different kinds, each tagged with its
connector. See [Other brokers](other-brokers.md#mixed-broker-groups).
