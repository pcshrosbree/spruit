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
partition-source surface, with the core merging them as it merges any group.

## Decision

- Mixed-broker groups are built from per-broker connectors. Each broker is fronted by a
  connector that presents the same partition-source surface, and the core merges them exactly
  as it merges any group. No new layer is needed.
- Spruit never builds a multiplexing source that hides several brokers behind one connector.
- The connector interface ([decision 0007](0007-connector-interface-stays-internal.md)) must not
  rule mixed groups out. Each connector supplies:
  - a monotone merge time: broker append time where available, otherwise a running maximum;
  - a common envelope: the shared event type as the lowest common denominator, with
    broker-specific extras carried separately, and payload schema left to the consumer;
  - tagged positions, so a group checkpoint can be a vector of positions of different kinds,
    each tagged with its connector;
  - watermarks with the same meaning as in [invariant 10](../design/invariants.md).
- Each group has an explicit stall policy for a backend that is unavailable: wait, which
  preserves order, or carry on and emit a gap item, which gives up determinism for that
  stretch.

## Consequences

- There is one merge, in the core, and each connector can be tested alone.
- Every connector carries the cost of the common surface, such as maintaining a running maximum
  where the broker's timestamps can go backwards.
- The core treats a position as opaque but ordered, since its type differs between brokers.
