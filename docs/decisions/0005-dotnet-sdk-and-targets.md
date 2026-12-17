# 0005. .NET SDK and target frameworks

- **Status:** Proposed. Waiting for the maintainer's confirmation.
- **Date:** 2026-12-16
- **Deciders:** Peter Shrosbree

## Context

On 16 December 2026 the supported .NET releases are:

| Release | Type | Latest runtime | Latest SDK |
| --- | --- | --- | --- |
| .NET 10 | Long-term support (to November 2028) | 10.0.16 | 10.0.405 |
| .NET 11 | Standard-term support | 11.0.1 | 11.0.101 |

.NET 8 and 9 are out of support. A library should run on the long-term release that most
services use, and on the newest release, so that users who move early are not held back.

## Decision

- **Target frameworks:** every library targets `net10.0;net11.0`. Tests run on both.
- **SDK:** `global.json` pins SDK `11.0.101` with `rollForward: latestPatch`. The .NET 11 SDK
  builds both targets.
- **Language:** the C# and F# language versions are the SDK defaults for each target.
- Add `net12.0` when .NET 12 ships. Drop `net11.0` when it leaves support, and move the floor
  to .NET 12 only after .NET 10 leaves support.

## Consequences

- Users on the current long-term release are served.
- Building on two target frameworks doubles build and test time for .NET.
- APIs new in .NET 11 need `#if NET11_0_OR_GREATER` guards, or must wait.

## Alternatives considered

- **`net10.0` only.** Simpler, and users on .NET 11 could still use the package. Rejected
  because testing on .NET 11 catches runtime behaviour changes early.
- **Also `netstandard2.0`.** Would reach .NET Framework, but rules out `IAsyncEnumerable`
  without polyfills, modern span APIs and the performance the reader needs.
