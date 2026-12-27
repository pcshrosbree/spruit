# 0027. The core packages take only the dependencies their function needs

> *The core packages are `Spruit.Core` and `Spruit.EventHubs` in .NET, and `spruit-core` and
> `spruit-eventhubs` in Rust: the core layer and the Event Hubs connector. A user reading Event
> Hubs takes the two for their language. A core package takes a dependency only when the dependency
> provides a capability that the package's function requires, or is a small, widely used
> convenience that meets the conditions of item 3. Support for anything else, such as a
> resilience, rate-limiting or fault-injection library, goes in a separate optional package. The
> blob coordination back end is such a package. Dependencies used only to build and test Spruit
> itself are outside the rule.*

- **Status:** Superseded in part by [0035](0035-an-unexpected-capture-schema-stops-the-read.md), [0036](0036-who-owns-an-events-memory.md), [0072](0072-the-storage-library.md) and [0099](0099-storage-dependencies-logs-and-two-rules-for-retries.md)
- **Date:** 2026-12-21
- **Deciders:** Peter Shrosbree
- **Issue:** none

## Context

A user who adds a package to a build also takes the dependencies it passes on, and theirs. Each one
is code the user must trust, update and license, and it can clash with a version the user's own
code needs. A dependency that a package passes on to every user of that package costs all of them,
whether or not they use the feature it serves.

Some libraries are useful to some users of a stream reader and not to others: resilience
pipelines such as Polly, rate limiters such as `governor`, and fault-injection tools such as
`fail` and `turmoil`. Spruit may offer support for them, but that support should cost nothing
to a user who does not want it.

[Architecture](../design/architecture.md#proposed-packages) proposes the packages for both
languages, in three layers: the connector, the core and the adapters. None of them is implemented
yet. The adapters are proposed as separate packages with their own dependencies, such as
`FSharp.Core` for `Spruit.FSharp`. Records, accepted or proposed, and the design pages require
these capabilities of the Event Hubs connector:

- an AMQP library behind a narrow interface: AMQP Lite in .NET and `fe2o3-amqp` in Rust
  ([decision 0010](0010-amqp-transport.md)); [decision 0018](0018-dotnet-amqp-transport-microsoft-azure-amqp.md),
  proposed, would replace AMQP Lite with `Microsoft.Azure.Amqp`;
- tokio and `azure_identity` in Rust ([decision 0011](0011-rust-runtime-and-credentials.md));
- Arrow arrays, which the Rust reader decodes events into ([decision 0009](0009-rust-output-is-columnar.md));
- a generic Avro library, which the decoder falls back to when a file's schema differs
  ([decision 0012](0012-hand-written-avro-decoder.md));
- blob access with ranged reads, whose library is still to be chosen.

On 21 December 2026, `spruit-core` and `spruit-eventhubs` declare no dependencies. `Spruit.EventHubs`
references `Spruit.Core`, and that reference passes on to its users. Otherwise the two .NET
libraries reference only Source Link and analyzers, all with `PrivateAssets="all"`, so none of those
passes on.

## Decision

1. **The core packages** are `Spruit.Core` and `Spruit.EventHubs` in .NET, and `spruit-core` and
   `spruit-eventhubs` in Rust. `Spruit.Core` and `spruit-core` hold the core layer;
   `Spruit.EventHubs` and `spruit-eventhubs` hold the Event Hubs connector. In this record "core
   packages" means these four; the core layer on the architecture page is one part of them.
2. **A core package takes a dependency only when the dependency provides a capability that the
   package's function requires.** That function is what the accepted decision records and the
   design pages require the package to do. A capability counts even if only some users reach it,
   such as the generic Avro fallback. Whether to take a library for a required capability or to
   write it in Spruit is a separate choice, made as before; decision 0012 is an example.
3. **A small convenience may also be taken** when it is small and widely used, and costs users no
   more at run time than the same code written by hand, apart from diagnostics that stay off
   until a user turns them on. The pull request that adds it gives that reason: the crate or
   package with the features it turns on, what it brings in, how widely it is used, and its
   run-time cost against the same code written by hand. The Rust guide's `thiserror` and `tracing`
   meet this: `thiserror` generates the code a person would otherwise write, and a disabled
   `tracing` callsite checks whether a subscriber is interested in it and records nothing.
4. **Support for anything else goes in an optional package,** a separate package that a user adds
   only if they want it, and that takes its own dependencies. Resilience, rate-limiting and
   fault-injection libraries, such as Polly, `governor`, `fail` and `turmoil`, are never normal
   dependencies of a core package. An optional package is a separate package in both languages,
   not a Cargo feature of a core crate.
5. **The blob coordination back end is an optional package, not a core package.**
   `Spruit.Coordination.Blobs` and `spruit-coord-blobs` carry their own dependencies, as the adapters
   do. The core layer keeps the coordinator and checkpoint-store interfaces. Where a back end that
   takes no dependency of its own, such as static assignment, is packaged is not decided here.
6. **The rule covers what a core package passes on to its users:** its normal dependencies, the
   features it turns on in them, and any Rust build-dependency or procedural macro that a user's
   build of the package compiles. Dependencies used only to build and test Spruit itself are outside the
   rule: Rust `[dev-dependencies]`, including a procedural macro used only in tests; the packages of
   the .NET test projects; and tools and analyzers that a .NET project references with
   `PrivateAssets="all"`, as long as nothing they produce adds a package or library to what ships.
   These are still reviewed like any other change, and in Rust `cargo deny` checks their licences
   and advisories too ([the Rust guide](../contributing/rust.md#dependencies)).
7. **A pull request that adds a dependency the rule covers says which required capability needs
   it,** and names the record or design page that requires that capability; for a small
   convenience, it gives item 3's reason instead.

The libraries that the target framework or the Rust toolchain itself supplies are not dependencies
in this sense.

## Consequences

- A core package adds no dependency for an integration that only some users want.
- Each dependency the rule covers has a stated reason that a reviewer can check: a capability
  that the records or the design require, or item 3's conditions.
- A small convenience, such as `thiserror` or `tracing`, may be taken under item 3's conditions;
  any other convenience is not.
- A user who stores checkpoints in blob storage adds the blob back end's package for their
  language.
- Support for a resilience, rate-limiting or fault-injection library, if Spruit offers it, is an
  optional package. Such a package can use only what the core packages make public;
  [decision 0007](0007-connector-interface-stays-internal.md) keeps the connector interface
  internal until a second connector exists.
- The licence rule of [decision 0003](0003-licensing.md) applies to every dependency as before;
  this record adds a second test, it does not replace that one.
- Changing this rule follows [decision 0001](0001-record-decisions.md): a new record that
  supersedes this one.

## Alternatives considered

### Cargo features on the core crates

A core crate could carry an optional dependency behind a Cargo feature, as many crates do. This was
not chosen. NuGet has no feature that a consumer can switch on to add a dependency to a published
package, so the two implementations would offer the same support in different shapes. Cargo also
unifies a crate's features where several crates in a build depend on the same version of it in
the normal way: if one
of them turns a feature on, all of them get it, so a user can take the dependency without asking
for it.

### The blob coordination back end in the core packages

The core packages could include the blob back end, so that a user who keeps checkpoints in blob
storage needs no extra package, and the back end might share a storage library with the connector's
blob access. This was not chosen. The core layer is broker-agnostic, the coordinator's back ends are
pluggable, and a user of another back end would still take the blob back end and any dependencies
it adds.

## References

- [Architecture](../design/architecture.md#proposed-packages): the proposed packages and the three
  layers.
- [Coordination and checkpoints](../design/coordination.md): the coordinator's back ends.
- [Decision 0003](0003-licensing.md): the licence each dependency must have.
- [Decision 0007](0007-connector-interface-stays-internal.md): the connector interface stays
  internal.
- [The Rust coding conventions](../contributing/rust.md#dependencies) and
  [the .NET coding conventions](../contributing/dotnet.md#build-settings) point here.
