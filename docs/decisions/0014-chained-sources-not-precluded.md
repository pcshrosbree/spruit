# 0014. Chained sources: neither built nor precluded

- **Status:** Accepted
- **Date:** 2026-12-16
- **Deciders:** Peter Shrosbree

## Context

The partition-source surface that allows [mixed-broker groups](0013-mixed-broker-groups-through-connectors.md)
would also allow chaining: history from one backend, continuing in another, as in a migration
from Event Hubs to Kafka. It is the seam logic of the
[per-partition reader](../design/reader.md) one level up: prove continuity where one source
ends and the next begins, and report a gap where it cannot be proven.

It is outside the current scope, and building it now would shape the connector interface
around a need that no current use has.

## Decision

- Chained sources are not planned, and are not built.
- Nothing in the design may preclude them. A change that would rule chaining out needs its own
  decision record.

## Consequences

- No code or interface cost now.
- Reviewers of the connector interface, when it is extracted, check that chaining remains
  possible.
