# 0008. Pull-based primary API: `IAsyncEnumerable` and `Stream` of stream items

- **Status:** Accepted
- **Date:** 2026-12-16
- **Deciders:** Peter Shrosbree

## Context

Spruit promises backpressure end to end: every buffer is bounded, and a slow consumer stalls
the reader rather than growing memory or losing events
([invariant 13](../design/invariants.md)). Catching up from the archive can produce events far
faster than a consumer handles them, so the shape of the public API decides whether that
promise can be kept.

A pull API keeps it by construction: the reader produces the next item only when the consumer
asks. A push API such as Rx has no backpressure of its own.

## Decision

- **.NET:** the primary API is pull: an `IAsyncEnumerable` of stream items, per partition or
  per group.
- **Rust:** the primary API is a `Stream` of an item enum with the same four cases as .NET.
- **Stream items** are a union of event batches, watermarks, mode changes and gaps
  ([invariant 9](../design/invariants.md)).
- **.NET event batches** own pooled memory. Bodies are `ReadOnlyMemory<byte>` slices of the
  batch buffer, and the public API documents how long they stay valid.
- **Push adapters sit on top of the pull API.** The Rx adapter pushes batches and calls
  `OnNext` synchronously from the reader loop, so a slow subscriber stalls the reader.

## Consequences

- Backpressure needs no extra mechanism in the core.
- Consumers who want push semantics use an adapter, and get the reader's pace, not a buffer.
- Callers must respect the body lifetime rule in .NET; a body kept beyond its batch's lifetime
  is a bug in the caller. The rule must be documented where callers will see it.
