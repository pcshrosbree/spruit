# 0011. Rust runtime and credentials: tokio and azure_identity

- **Status:** Superseded in part by [0059](0059-a-hubs-settings-are-plain-data.md) and [0072](0072-the-storage-library.md)
- **Date:** 2026-12-16
- **Deciders:** Peter Shrosbree

## Context

The Rust crates need an async runtime for AMQP and blob I/O. They also need a way to obtain
Entra ID tokens for CBS authentication and for Azure Storage. A library tied to one runtime ties its
users to that runtime too, so the choice is made once and applies to every crate.

## Decision

- The async runtime is tokio.
- Entra ID tokens come from `azure_identity`.

## Consequences

- Users of the Rust crates run them on tokio.
- Every dependency that does I/O, including `fe2o3-amqp`
  ([decision 0010](0010-amqp-transport.md)) and the blob library still to be chosen, must work
  on tokio. Each one must be checked for tokio support when it is added.

## Open

The blob access library is not decided. The three candidates are `object_store`, the official
Azure storage crate and plain `reqwest`. The only hard requirements are working on tokio and
supporting ranged GET. The spike, an early experiment against the real service, decides.
