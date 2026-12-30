# 0010. AMQP transport: AMQP Lite and fe2o3-amqp behind narrow interfaces

- **Status:** Superseded in part by [0018](0018-dotnet-amqp-transport-microsoft-azure-amqp.md), [0059](0059-a-hubs-settings-are-plain-data.md), [0101](0101-how-spruit-connects.md) and [0160](0160-rust-speaks-amqp-itself.md)
- **Date:** 2026-12-16
- **Deciders:** Peter Shrosbree

## Context

The live reader needs three AMQP controls that the Event Hubs client libraries do not expose
together:

- opening a receiver link filtered from a given sequence number, inclusive, for the seam
  check, which checks continuity where the reader moves from the archive to the hub
  ([invariant 4](../design/invariants.md));
- setting the receiver epoch from the coordinator's fencing token
  ([decision 0016](0016-groups-are-the-unit-of-assignment.md));
- managing link credit explicitly.

In both languages, the transport must provide these three controls. It must also provide CBS
token authentication (Entra ID and SAS), last-enqueued-event tracking, and the management link
for partition properties.

- **.NET.** AMQP Lite is a general AMQP 1.0 library. Spruit's maintainer has used it directly
  against Event Hubs before. `Microsoft.Azure.Amqp` is the alternative.
- **Rust.** `fe2o3-amqp` is an AMQP 1.0 library with companion crates for CBS and management,
  both labelled experimental. `azeventhubs` (unofficial, by the `fe2o3-amqp` author) and the
  official `azure_messaging_eventhubs` are useful references for protocol details. The official
  crate first shipped in February 2025 and was at 0.10.0 in January 2026. These facts about
  the crates come from search listings and are to be re-checked before anything relies on
  them.

## Decision

- **.NET:** use AMQP Lite directly, behind a narrow internal transport interface.
- **Rust:** build directly on `fe2o3-amqp`, with its CBS and management crates, behind a narrow
  transport trait.
- One connection per namespace, with links multiplexed over it.
- The transport interfaces stay internal. In-memory fakes implement them for tests
  ([Testing strategy](../design/testing-strategy.md#fakes)).

## Consequences

- Spruit owns the seam-check, epoch and link-credit behaviour it depends on.
- Spruit also owns protocol details that a client library would otherwise handle, such as CBS
  token renewal.
- The narrow interfaces keep a later change of library contained.

## Open

- Whether `Microsoft.Azure.Amqp` would serve better than AMQP Lite. The answer depends on how
  actively each is maintained, which has not been checked yet.
- How mature CBS support in `fe2o3-amqp` is.
- The official `azure_messaging_eventhubs` crate is to be revisited when it reaches 1.0.
