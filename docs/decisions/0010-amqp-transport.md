# 0010. AMQP transport: AMQP Lite and fe2o3-amqp behind narrow interfaces

- **Status:** Accepted
- **Date:** 2026-12-16
- **Deciders:** Peter Shrosbree

## Context

The live reader needs control over AMQP that the Event Hubs client libraries do not expose as a
whole: opening a receiver at an inclusive sequence number for the seam check
([invariant 4](../design/invariants.md)), setting the receiver epoch from the coordinator's
fencing token ([decision 0016](0016-groups-are-the-unit-of-assignment.md)), and managing link
credit explicitly.

Required from the transport, in both languages: CBS token authentication (Entra ID and SAS), a
receiver link filtered by sequence number, the receiver epoch, explicit link credit,
last-enqueued-event tracking, and the management link for partition properties.

- **.NET.** AMQP Lite is a general AMQP 1.0 library. The maintainer has used it directly against
  Event Hubs before. `Microsoft.Azure.Amqp` is the alternative.
- **Rust.** `fe2o3-amqp` is an AMQP 1.0 library with companion crates for CBS and management,
  both labelled experimental. `azeventhubs` (unofficial, by the `fe2o3-amqp` author) and the
  official `azure_messaging_eventhubs` are useful references for protocol details. The official
  crate first shipped in February 2025 and was at 0.10.0 in January 2026. These crate facts come
  from search listings and are to be re-read before being relied on.

## Decision

- **.NET:** use AMQP Lite directly, behind a narrow internal transport interface.
- **Rust:** build directly on `fe2o3-amqp`, with its CBS and management crates, behind a narrow
  transport trait.
- One connection per namespace, with links multiplexed over it.
- The transport interfaces stay internal. In-memory fakes implement them for tests
  ([Testing strategy](../design/testing-strategy.md#fakes)).

## Consequences

- Spruit owns the seam, epoch and credit behaviour it depends on.
- Spruit also owns protocol details that a client library would otherwise handle, such as CBS
  token renewal.
- The narrow interfaces keep a later change of library contained.

## Open

- Whether `Microsoft.Azure.Amqp` would serve better than AMQP Lite. It depends on how actively
  each is maintained, which is not yet checked.
- How mature CBS support in `fe2o3-amqp` is.
- The official `azure_messaging_eventhubs` crate is to be revisited when it reaches 1.0.
