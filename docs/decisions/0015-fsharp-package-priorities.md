# 0015. F# package priorities

- **Status:** Accepted
- **Date:** 2026-12-16
- **Deciders:** Peter Shrosbree

## Context

`Spruit.FSharp` is an F# surface over the C# core ([.NET and F#](../design/dotnet.md)). F# can
use the compiler to make some of Spruit's rules hard to break. For example, it can warn callers
who do not handle gaps ([invariant 7](../design/invariants.md)) and keep sequence numbers
separate from offsets. F# also offers features that would add more cost than value here.

## Decision

The list is in order of value. Items 5 and 6 record what the package leaves out or defers.

1. A discriminated union for stream items, so the compiler warns when a match leaves gaps
   unhandled.
2. Pipe-friendly modules with curried functions, and a union for the start position.
3. Units of measure on sequence numbers, offsets and ticks, so they cannot be mixed.
4. A small computation expression for source and group configuration, plus interop with
   `taskSeq` for consuming streams.
5. No custom operators.
6. Type providers are deferred.

## Consequences

- F# callers get a compiler warning if a match leaves gaps unhandled; ignoring a gap takes an
  explicit wildcard or gap case. They cannot pass an offset where a sequence number is expected.
- Without custom operators, the F# surface reads as ordinary function calls.
- Type providers are deferred for two reasons: the envelope schema never changes, and putting
  configuration in a provider needs Azure credentials at compile time. The one good fit is the
  payload. A type provider for it, generating payload types from Schema Registry or a sample
  Capture blob, would come later as an optional package.
