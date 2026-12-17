# 0015. F# package priorities

- **Status:** Accepted
- **Date:** 2026-12-16
- **Deciders:** Peter Shrosbree

## Context

`Spruit.FSharp` is an F# surface over the C# core ([.NET and F#](../design/dotnet.md)). F# can
make some of Spruit's rules hard to break at compile time, such as handling gaps
([invariant 7](../design/invariants.md)) and not mixing sequence numbers with offsets. It also
offers features that add cost without matching value here.

## Decision

In order of value:

1. Stream items as a discriminated union, so exhaustive matching forces callers to handle gaps.
2. Pipe-friendly modules with curried functions, and a union for start position.
3. Units of measure on sequence numbers, offsets and ticks, so they cannot be mixed.
4. A small computation expression for source and group configuration, plus `taskSeq` interop
   for consuming.
5. No custom operators.
6. Type providers are deferred.

## Consequences

- F# callers cannot silently ignore a gap, and cannot pass an offset where a sequence number is
  expected.
- Without custom operators, the F# surface reads as ordinary function calls.
- Type providers are deferred because the envelope schema never changes, and putting
  configuration in a provider needs Azure credentials at compile time. The one good fit is the
  payload, generated from Schema Registry or a sample capture blob, as an optional package
  later.
