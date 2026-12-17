# 0014. Chained sources: neither built nor precluded

- **Status:** Accepted
- **Date:** 2026-12-16
- **Deciders:** Peter Shrosbree

## Context

Chaining means reading a partition's history from one backend and continuing in another, as
in a migration from Event Hubs to Kafka. The partition-source surface is the interface through
which the core reads one partition. The surface that allows
[mixed-broker groups](0013-mixed-broker-groups-through-connectors.md) would also allow
chaining. Chaining applies the seam logic of the [per-partition reader](../design/reader.md)
one level up: prove continuity where one source ends and the next begins, and report a gap
where continuity cannot be proven.

Chaining is outside the current scope. Building it now would shape the connector interface
around a need that no current use case has.

## Decision

- Chained sources are not planned, and are not built.
- Nothing in the design may preclude them. A change that would rule chaining out needs its own
  decision record.

## Consequences

- The decision requires no code and no interface change now.
- When the connector interface is extracted, its reviewers check that chaining remains
  possible.
