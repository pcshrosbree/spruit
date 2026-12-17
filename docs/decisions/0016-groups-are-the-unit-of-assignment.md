# 0016. Groups are the unit of assignment; the fencing token is also the AMQP epoch

- **Status:** Accepted
- **Date:** 2026-12-16
- **Deciders:** Peter Shrosbree

## Context

The Event Processor assigns single partitions. It keeps one ownership record per partition,
scoped to one namespace, hub and consumer group, and relies on the AMQP receiver epoch for
exclusivity on the wire ([Platform facts](../design/platform-facts.md)). Spruit needs more than
that:

- A merged stream spans many partitions, often across hubs, namespaces and subscriptions
  ([Partition groups and merge](../design/groups-and-merge.md)). Assigning its partitions to
  different instances would split the merge.
- Spruit also reads from blobs, and blob reads have no broker-side guard. A stale owner reading
  the archive would not be stopped by the broker.

## Decision

- The coordinator assigns partition groups to service instances, never bare partitions. It
  assigns across the whole configured set of groups, not hub by hub.
- Configuration, not automatic balancing, sets which partitions form a group.
- Rebalancing is sticky: when instances join or leave, groups stay with their current
  instances where possible, rather than bouncing between them.
- Every ownership grant carries a fencing token. Checkpoint writes are conditional on it: a
  write succeeds only with the current token. In live mode the same token is used as the AMQP
  receiver epoch, so the broker disconnects a stale owner.
- Coordination back ends are pluggable: blob leases with ETag conditions, static assignment, and
  later a Kubernetes lease.

## Consequences

- Each group has one owner at a time, and its merge is never split across instances.
- A stale owner cannot commit a checkpoint, and in live mode the broker disconnects it.
- If a query joins on a key, whoever configures the groups is responsible for making all
  events for that key land in one group. Across several hubs, that depends on how producers
  chose the hub for each event.
- The token's form must suit both conditional writes and the receiver epoch. The specification
  (`spec/`) settles that form.
