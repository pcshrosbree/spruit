# 0013. Mixed-broker groups through per-broker connectors, never a multiplexing source

- **Status:** Accepted
- **Date:** 2026-12-16
- **Deciders:** Peter Shrosbree

## Context

A partition group may hold partitions from different brokers, for example Event Hubs and Kafka
side by side. This is a design goal, although only the Event Hubs connector is planned for now
([Other brokers](../design/other-brokers.md)).

There are two ways to get there. One is a multiplexing source: one connector that hides several
brokers behind itself. The other is one connector per broker, each presenting the same
partition-source surface: the interface through which the core reads one partition.

## Decision

- Mixed-broker groups are built from per-broker connectors. Each connector presents the same
  partition-source surface, and the core merges their partitions exactly as it merges any group.
  No new layer is needed.
- Spruit never builds a multiplexing source that hides several brokers behind one connector.
- The connector interface ([decision 0007](0007-connector-interface-stays-internal.md)) must not
  rule mixed groups out. Each connector supplies:
  - a monotone merge time, one that never goes backwards. This is the broker's append time
    where the broker provides one, and otherwise a running maximum of the timestamps seen;
  - a common envelope: the shared event type, which holds only the fields common to all
    brokers (the lowest common denominator). Broker-specific extras are carried separately,
    and the payload schema is left to the consumer;
  - positions tagged with their connector, so that a group checkpoint can be a vector of
    positions of different kinds;
  - watermarks with the same meaning as in [invariant 10](../design/invariants.md).
- Each group has an explicit stall policy for when a backend is unavailable. The policy is
  either to wait, which preserves order, or to carry on and emit a gap item
  ([invariant 7](../design/invariants.md)). Carrying on gives up determinism for that stretch of
  the stream.

## Consequences

- There is one merge, in the core, and each connector can be tested alone.
- Every connector carries the cost of the common surface. For example, where a broker's
  timestamps can go backwards, its connector carries the cost of maintaining a running maximum.
- The core treats a position as opaque but ordered: it compares positions without interpreting
  them, since their type differs between brokers.
