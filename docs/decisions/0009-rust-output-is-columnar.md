# 0009. Rust output is columnar on Arrow, with no row structs

- **Status:** Superseded in part by [0036](0036-who-owns-an-events-memory.md)
- **Date:** 2026-12-16
- **Deciders:** Peter Shrosbree

## Context

The main intended Rust consumer is a columnar Rust stream-processing engine built on Arrow,
which always works on Arrow columns. Decoding each event into a row struct and then transposing the rows into
columns costs one allocation and one copy per event. That cost falls on the reading path, where
speed is the library's reason to exist ([Performance](../design/performance.md)).

## Decision

- Rust output is columnar from the start. Avro blocks and AMQP messages are decoded straight
  into Arrow arrays, with no row structs in between.
- The envelope columns carry each event's metadata and body. The suggested columns are
  sequence number (`Int64`), offset (`Utf8`), enqueued time (`Timestamp`), partition key
  (`Utf8`) and body (`Binary`).
- The caller may supply a decoder that runs inside the reader and turns event bodies into
  payload columns.

## Consequences

- No intermediate row is allocated per event. The payload columns can be produced in the same
  pass as the envelope columns.
- Because the Rust and .NET implementations use different internal data structures, the
  cross-implementation tests compare the item streams each implementation produces, not their
  data structures ([Testing strategy](../design/testing-strategy.md)).
- A Rust caller who wants one event at a time reads it out of the columns.
