<p align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="docs/brand/logo/lockup-horizontal-dark.svg">
    <img alt="spruit" src="docs/brand/logo/lockup-horizontal.svg" width="232">
  </picture>
</p>

<p align="center"><b>One continuous stream per Event Hubs partition, from the Capture archive to the live tail.</b></p>

<p align="center">
  <a href="https://github.com/pcshrosbree/spruit/actions/workflows/ci.yml"><img alt="CI" src="https://github.com/pcshrosbree/spruit/actions/workflows/ci.yml/badge.svg?branch=main"></a>
  <a href="https://www.nuget.org/packages/Spruit.Core"><img alt="NuGet: Spruit.Core" src="https://img.shields.io/nuget/v/Spruit.Core?logo=nuget&label=Spruit.Core"></a>
  <a href="https://www.nuget.org/packages/Spruit.EventHubs"><img alt="NuGet: Spruit.EventHubs" src="https://img.shields.io/nuget/v/Spruit.EventHubs?logo=nuget&label=Spruit.EventHubs"></a>
  <a href="https://crates.io/crates/spruit-core"><img alt="crates.io: spruit-core" src="https://img.shields.io/crates/v/spruit-core?logo=rust&label=spruit-core"></a>
  <a href="https://crates.io/crates/spruit-eventhubs"><img alt="crates.io: spruit-eventhubs" src="https://img.shields.io/crates/v/spruit-eventhubs?logo=rust&label=spruit-eventhubs"></a>
  <a href="https://docs.rs/spruit-core"><img alt="docs.rs" src="https://img.shields.io/docsrs/spruit-core?logo=docsdotrs&label=docs.rs"></a>
</p>
<p align="center">
  <a href="https://dotnet.microsoft.com/download"><img alt=".NET 10 | 11" src="https://img.shields.io/badge/.NET-10%20%7C%2011-512BD4?logo=dotnet"></a>
  <a href="docs/decisions/0006-rust-toolchain-and-msrv.md"><img alt="Rust 1.100+" src="https://img.shields.io/badge/rust-1.100%2B-B7410E?logo=rust"></a>
  <a href="#licence"><img alt="Licence (.NET): MIT" src="https://img.shields.io/badge/licence%20(.NET)-MIT-blue"></a>
  <a href="#licence"><img alt="Licence (Rust): MIT OR Apache-2.0" src="https://img.shields.io/badge/licence%20(Rust)-MIT%20OR%20Apache--2.0-blue"></a>
</p>

---

Spruit is a client library for .NET and Rust that reads each Azure Event Hubs partition as one
continuous stream of events, reaching back as far as the partition's
[Capture](https://learn.microsoft.com/azure/event-hubs/event-hubs-capture-overview) archive goes.
Old events come from the Capture blobs in Azure Storage, recent ones from the hub over AMQP, and
the switch between the two is invisible to the consumer.

The name is Afrikaans and South African English for a small stream. Most English speakers say
"sproot"; either pronunciation is fine.

> **Status: design and set-up.** Nothing is usable yet. The first milestones are spikes against
> real Capture files, then a written specification, then the per-partition reader in both
> languages. See [the decision log](docs/decisions/README.md).

## Why

- Reading blobs is much faster than reading from the hub, and it does not use the hub's egress
  allowance.
- Capture keeps history long after the hub's retention (at most 7 or 90 days) has expired.
- Existing clients make you choose one source and stitch the two together by hand.

## What is planned

- A per-partition hybrid reader that moves between the archive and the live hub as often as
  it needs to, proving continuity at each seam and reporting any gap it cannot prove away.
- Starting anywhere: earliest, latest, a sequence number or a time.
- Partition groups: partitions from several hubs, namespaces and subscriptions merged into one
  deterministic, watermarked stream.
- A coordinator that assigns groups to service instances and stores checkpoints.
- Adapters for F#, Reactive Extensions and Trill (.NET), and Arrow record batches (Rust).

| .NET | Rust | Purpose |
| --- | --- | --- |
| `Spruit.Core` | `spruit-core` | Event type, stream items, groups, merge, interfaces |
| `Spruit.EventHubs` | `spruit-eventhubs` | Hybrid reader for Event Hubs with Capture |

More packages follow once the reader passes its fidelity tests.

## Repository layout

| Path | Contents |
| --- | --- |
| [`spec/`](spec/README.md) | Event model, stream items, seam and merge rules: the source of truth for both languages |
| [`testdata/`](testdata/README.md) | Golden Capture blobs, recorded AMQP messages and expected outputs |
| `dotnet/` | .NET and F# packages and their tests |
| `rust/` | Rust crates and their tests |
| [`tools/`](tools/README.md) | Capture inspector, event generator, benchmark harness |
| [`docs/decisions/`](docs/decisions/README.md) | Decision records |
| [`docs/contributing/`](CONTRIBUTING.md) | Coding, testing and workflow conventions |
| [`docs/brand/`](docs/brand/README.md) | Logo, icons and other brand assets |

## Building

You need the .NET SDK named in [`global.json`](global.json), the Rust toolchain named in
[`rust-toolchain.toml`](rust-toolchain.toml) and [`just`](https://github.com/casey/just).

```sh
just check      # every format check, lint, build and test, both languages
just --list     # all recipes
```

## Contributing

See [CONTRIBUTING.md](CONTRIBUTING.md). By contributing you agree that your contributions are
licensed as described below.

## Licence

Each language follows its own ecosystem's usual licence
([decision 0003](docs/decisions/0003-licensing.md)).

**.NET** — everything under [`dotnet/`](dotnet/), including the NuGet packages, is licensed
under the MIT licence ([dotnet/LICENSE](dotnet/LICENSE)).

**Rust and everything else** — the Rust crates under [`rust/`](rust/), and the specification,
test data, tools and documentation, are licensed under either of

- Apache License, Version 2.0 ([LICENSE-APACHE](LICENSE-APACHE) or
  <https://www.apache.org/licenses/LICENSE-2.0>)
- MIT licence ([LICENSE-MIT](LICENSE-MIT) or <https://opensource.org/licenses/MIT>)

at your option.

Contributions to `dotnet/` are accepted under the MIT licence. Unless you explicitly state
otherwise, any other contribution intentionally submitted for inclusion in the work by you, as
defined in the Apache-2.0 licence, shall be dual licensed as above, without any additional
terms or conditions.
