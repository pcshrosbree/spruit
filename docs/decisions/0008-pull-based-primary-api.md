# 0008. Pull-based primary API: `IAsyncEnumerable` and `Stream` of stream items

- **Status:** Superseded in part by [0036](0036-who-owns-an-events-memory.md)
- **Date:** 2026-12-16
- **Deciders:** Peter Shrosbree

## Context

Spruit promises backpressure end to end: every buffer is bounded, and a slow consumer stalls
the reader, so memory does not grow and no events are lost
([invariant 13](../design/invariants.md)). Catching up from the archive can produce events far
faster than a consumer handles them, so the shape of the public API decides whether that
promise can be kept.

A pull API keeps that promise by construction: the reader produces the next item only when the
consumer asks. A push API such as Rx has no backpressure of its own.

## Decision

- **Stream items** are a union of event batches, watermarks, mode changes and gaps
  ([invariant 9](../design/invariants.md)).
- **.NET:** the primary API is pull-based. It exposes an `IAsyncEnumerable` of stream items
  per partition or per [partition group](../design/groups-and-merge.md).
- **Rust:** the primary API is a `Stream` of an item enum with the same four cases as .NET.
- **.NET event batches** own pooled memory. Event bodies are `ReadOnlyMemory<byte>` slices of
  the batch buffer, and the public API documents how long they stay valid.
- **Push adapters sit on top of the pull API.** The Rx adapter pushes batches and calls
  `OnNext` synchronously from the reader loop, so a slow subscriber stalls the reader.

## Consequences

- Backpressure needs no extra mechanism in the core.
- Consumers who want push semantics use an adapter. They get the reader's pace, with no buffer
  between the reader and the subscriber.
- In .NET, callers must respect the body lifetime rule: a body kept beyond its batch's
  lifetime is a bug in the caller. The rule must be documented where callers will see it.
