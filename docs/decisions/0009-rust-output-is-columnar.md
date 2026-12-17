# 0009. Rust output is columnar on Arrow, with no row structs

- **Status:** Accepted
- **Date:** 2026-12-16
- **Deciders:** Peter Shrosbree

## Context

The main Rust consumer in view is Ferrill, a columnar Rust stream-processing engine on Arrow
(separate project), which is always columnar on Arrow buffers. Decoding each event into a row
struct and then transposing rows into columns costs an allocation and a copy per event, on the
path where speed is the library's reason to exist ([Performance](../design/performance.md)).

## Decision

- Rust output is columnar from the start. Avro blocks and AMQP messages are decoded straight
  into Arrow arrays, with no row structs in between.
- Suggested envelope columns: sequence number (`Int64`), offset (`Utf8`), enqueued time
  (`Timestamp`), partition key (`Utf8`), body (`Binary`).
- The caller may supply a body-to-columns decoder that runs inside the reader.

## Consequences

- No per-event allocation for an intermediate row; payload columns can be produced in the same
  pass as the envelope.
- The Rust and .NET internals differ in shape, so the cross-implementation tests compare item
  streams, not data structures ([Testing strategy](../design/testing-strategy.md)).
- A Rust caller who wants one event at a time reads it out of the columns.
