# 0005. .NET SDK and target frameworks

- **Status:** Superseded in part by [0198](0198-ci-asks-for-the-exact-dotnet-sdk.md)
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
- **SDK:** `global.json` sets SDK `11.0.101`, and its `rollForward: latestPatch` setting also
  accepts later patches in the same feature band (`11.0.1xx`). The .NET 11 SDK builds both
  targets.
- **Language:** the C# and F# language versions are the SDK defaults for each target.
- Add `net12.0` when .NET 12 ships. Drop `net11.0` when .NET 11 leaves support. Move the floor
  (the oldest target, now `net10.0`) to .NET 12 only after .NET 10 leaves support.

## Consequences

- Users on the current long-term release, .NET 10, are served.
- Building and testing on two target frameworks doubles the .NET build and test time.
- Code that uses APIs new in .NET 11 needs `#if NET11_0_OR_GREATER` guards, or must wait
  until `net10.0` is dropped.

## Alternatives considered

- **`net10.0` only.** Simpler, and users on .NET 11 could still use the package. Rejected
  because testing on .NET 11 catches runtime behaviour changes early.
- **Also `netstandard2.0`.** Would reach .NET Framework. But it rules out `IAsyncEnumerable`
  without polyfills, and it rules out modern span APIs and the performance that Spruit's reader
  needs.
