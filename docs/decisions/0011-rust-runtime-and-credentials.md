# 0011. Rust runtime and credentials: tokio and azure_identity

- **Status:** Accepted
- **Date:** 2026-12-16
- **Deciders:** Peter Shrosbree

## Context

The Rust crates need an async runtime for AMQP and blob I/O, and a way to obtain Entra ID tokens
for CBS authentication and for storage. A library that ties itself to a runtime ties its users
to it too, so the choice is made once, for every crate.

## Decision

- The async runtime is tokio.
- Tokens come from `azure_identity`.

## Consequences

- Users of the Rust crates run them on tokio.
- Every dependency that does I/O, including `fe2o3-amqp`
  ([decision 0010](0010-amqp-transport.md)) and the blob library still to be chosen, must work
  on tokio. Check this when each is added.

## Open

The blob access library is not decided: `object_store`, the official storage crate, or plain
`reqwest`. Ranged GET is the only hard requirement. The spike decides.
