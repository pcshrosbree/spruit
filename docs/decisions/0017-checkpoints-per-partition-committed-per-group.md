# 0017. Checkpoints are stored per partition and committed per group

- **Status:** Superseded in part by [0026](0026-merge-time-is-a-running-maximum.md)
- **Date:** 2026-12-16
- **Deciders:** Peter Shrosbree

## Context

A merged stream's position is not one number: it is a position for each of its partitions.
Groups are set by configuration ([decision 0016](0016-groups-are-the-unit-of-assignment.md)),
so they can be changed, and each partition's position must survive the change. A partition's
position is the sequence number of the last event delivered from it, whether that event
came from the archive or from the hub ([invariant 2](../design/invariants.md)).

Existing Event Processor checkpoints hold an offset and a sequence number per partition
([Platform facts](../design/platform-facts.md)).

## Decision

- Checkpoints are stored per partition: sequence number, offset and enqueued time.
- A group's checkpoints are committed together in one write, conditional on the owner's
  fencing token. A merged stream's checkpoint is a vector, one position per partition.
- Existing Event Processor checkpoints can be imported, as a migration path.

## Consequences

- Regrouping never loses position, because storage is per partition.
- A group commit is atomic: after a failure, all of a group's partitions resume from the
  group's last commit. Delivery is at-least-once from that checkpoint
  ([invariant 14](../design/invariants.md)).
- When groups mix brokers, the vector holds positions of different kinds, each tagged with its
  connector ([decision 0013](0013-mixed-broker-groups-through-connectors.md)).
- The Event Processor's checkpoint format changes once geo-replication is enabled on a hub, so
  the import must handle both formats.
