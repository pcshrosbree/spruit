<p align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="assets/readme/spruit-readme-banner-1280x640-dark.svg">
    <img alt="Spruit: an open source event stream library for .NET and Rust. Multiple sources. One continuous stream. Event Hubs Capture and a live feed join into one stream." src="assets/readme/spruit-readme-banner-1280x640.svg" width="100%">
  </picture>
</p>

<p align="center">
  <a href="https://github.com/pcshrosbree/spruit/actions/workflows/ci.yml"><img alt="CI" src="https://github.com/pcshrosbree/spruit/actions/workflows/ci.yml/badge.svg?branch=main"></a>
  <a href="https://dotnet.microsoft.com/download"><img alt=".NET 10 | 11" src="https://img.shields.io/badge/.NET-10%20%7C%2011-885037?logo=dotnet"></a>
  <a href="docs/decisions/0006-rust-toolchain-and-msrv.md"><img alt="Rust 1.100+" src="https://img.shields.io/badge/rust-1.100%2B-885037?logo=rust"></a>
  <a href="#licence"><img alt="Licence (.NET): MIT" src="https://img.shields.io/badge/licence%20(.NET)-MIT-17625A"></a>
  <a href="#licence"><img alt="Licence (Rust): MIT OR Apache-2.0" src="https://img.shields.io/badge/licence%20(Rust)-MIT%20OR%20Apache--2.0-17625A"></a>
</p>

# Spruit

**One continuous stream per Event Hubs partition, from the Capture files to live events.**

Spruit is a client library for .NET and Rust, now being designed and built, that will read each Azure
Event Hubs partition as one continuous stream of events, reaching back as far as the partition's
[Capture](https://learn.microsoft.com/azure/event-hubs/event-hubs-capture-overview) files go.
Old events come from the Capture blobs in Azure Storage, recent ones from the hub over AMQP, and
the switch between the two is automatic. Every switch yields a mode-change item, which the
consumer may watch for or ignore.

> **Status: early development.** Nothing is released yet, and Spruit has no public way yet to read from Azure. A program can
> read the events of one Capture file, in both languages: from a local disk, one block at a time,
> or from bytes that it has, for example from a download or a test. Inside the .NET library, a first version of the
> per-partition reader goes from a partition's files in storage on to the live hub, in one stream. It isn't public yet. It
> can start at the earliest event, at a sequence number, at a time, at or after an offset, at the newest event, or from a checkpoint. An earlier version passed [one run on Azure](spikes/results/first-read-run.md) from the earliest event, with one small hub. What
> was added since has met only our own tests. Inside the Rust library, a first version goes from the files on to the hub too. It can start at the same places, but at most of them it still takes its first files from memory. It isn't public yet either. The reader is being built part by part, from a
> written specification and spikes (short experiments) against real Capture files. See [the roadmap](ROADMAP.md), [the design](docs/design/README.md)
> and [the decision log](docs/decisions/README.md); the design and the decisions are also on
> [the documentation site](https://pcshrosbree.github.io/spruit/).

The name is Afrikaans and South African English for a small stream. It is pronounced /sprœɪt/
or, more simply, "sprate", to rhyme with "plate" ([Dictionary of South African
English](https://dsae.co.za/entry/spruit/e06804)). Many say "sproot"; that is fine too.

## Why

- Capture keeps history long after the hub's retention period has ended, for as long as the
  storage account keeps the blobs. A Standard hub keeps
  events for at most 7 days, Premium and Dedicated for 90; a compacted hub eventually keeps only
  the latest event per key.
- Blob reads are not bound by the hub's limits on concurrent readers, and do not use its egress
  allowance. A consumer that can accept
  running about one Capture window behind the hub can read from the blobs alone; that lag is a
  target while Capture and storage are healthy, not a bound.
- Microsoft's client library reads the hub, so a program that also needs the older events in the
  Capture files has to read those separately and stitch the two together by hand. Spruit will do
  that for it, with one checkpoint for both sources, a check where they join, and a gap item in the
  stream if that check fails and the reader goes on elsewhere;
  [Why Spruit](docs/design/why-spruit.md) says what else it will add, and what it does not do.

Spruit does not depend on being faster. An early experiment, spike B, compared a simple blob reader
with a tuned SDK receiver, on one partition of one Premium hub and one Standard hub. The blob
reader gave about 1.9 times the receiver's events per second on Premium, and about 25 times on
Standard. The receiver's speed varied widely in tuning, so neither figure is a promise for other hubs ([Performance](docs/design/performance.md)).

## What is planned

- A public per-partition hybrid reader that will move between the files and the live hub as often as
  it needs to. Both libraries have a first version inside. So far, only .NET's can go back to the files. At each seam (a switch between the two) it checks continuity,
  and reports a possible gap if it goes on without having established it.
- Starting anywhere: the oldest event, only new events, a time, a sequence number, an offset or a checkpoint. The first versions
  inside both libraries can already do all of these.
- Sending events with an identifier and a counter in each, and using both when reading, to find
  missing and repeated events. This is planned for the first release. The first
  release requires a .NET writer. When a Rust writer will ship is open.
- Partition groups: partitions from several hubs, namespaces and subscriptions merged into one
  deterministic, watermarked stream (unless a group is set to carry on through a stall; see
  [Stall policy](docs/design/groups-and-merge.md#stall-policy)).
- A coordinator that assigns groups to service instances and stores checkpoints.
- Adapters for F#, Reactive Extensions and Trill (.NET), and Arrow record batches (Rust).

| .NET | Rust | Purpose |
| --- | --- | --- |
| `Spruit.Core` | `spruit-core` | Event type, stream items, groups, merge, interfaces |
| `Spruit.EventHubs` | `spruit-eventhubs` | Hybrid reader for Event Hubs with Capture |
| `Spruit.Envelopes` | `spruit-envelopes` | Reads the identifier and the number that a sender gave an event, in [Spruit's format](spec/envelopes.md), and numbers the events that your own program sends |

More packages follow. Those that build on the reader wait until it passes its fidelity tests, which check that reading the
same range from Capture and from the hub gives the same events, as
[invariant 8](docs/design/invariants.md) defines it.

## Repository layout

| Path | Contents |
| --- | --- |
| [`docs/design/`](docs/design/README.md) | The design: how Spruit is meant to work, and why |
| [`docs/decisions/`](docs/decisions/README.md) | Decision records |
| [`spec/`](spec/README.md) | The specification, the source of truth for both languages: Capture files, event model, stream items, seam and merge rules, and the format of events that carry a number |
| [`testdata/`](testdata/README.md) | Golden Capture files and expected outputs, shared by both languages, and AMQP messages, made-up ones and recorded ones that a hub sent |
| `dotnet/` | .NET packages and their tests. A program can read one Capture file with `Spruit.EventHubs`, and the identifier and the number that a sender gave an event with `Spruit.Envelopes`. A program can also use `Spruit.Envelopes` to number the events that it sends with a client of its own. `Spruit.Core` has no public types yet. More is built inside, and [the roadmap lists it](ROADMAP.md#where-to-start). F# packages are planned |
| `rust/` | Rust crates and their tests. A program can read one Capture file with `spruit-eventhubs`, and the identifier and the number that a sender gave an event with `spruit-envelopes`. A program can also use `spruit-envelopes` to number the events that it sends with a client of its own. `spruit-core` has no public types yet. More is built inside, and [the roadmap lists it](ROADMAP.md#where-to-start) |
| [`tools/`](tools/README.md) | `tasks.cs`, the contributor tasks for .NET coverage and the docs build, and the brand-asset check. Planned: a Capture inspector, an event generator and a benchmark harness |
| [`docs/contributing/`](docs/contributing/) | Coding, testing and workflow conventions; start with [CONTRIBUTING.md](CONTRIBUTING.md) |
| [`docs/site/`](docs/site/README.md) | Source of the documentation site |
| [`assets/`](assets/README.md) | Logo, icons and other brand assets |

## Building

Everyone needs git and [`just`](https://github.com/casey/just) 1.38.0 or later, and on
Windows PowerShell 7 (`pwsh`) and Git for Windows. Beyond that, install only the language you work on:

- **Rust:** the toolchain named in [`rust-toolchain.toml`](rust-toolchain.toml),
  [`cargo-nextest`](https://nexte.st/) and [`cargo-deny`](https://embarkstudios.github.io/cargo-deny/);
- **.NET:** the SDK named in [`global.json`](global.json), and the .NET 10 runtime for the
  `net10.0` tests.

[CONTRIBUTING.md](CONTRIBUTING.md#setting-up) lists these and the optional lint tools.

```sh
just check         # repository lints, then the Rust and .NET checks: needs both languages
just rust-check    # Rust only
just dotnet-check  # .NET only
just --list        # all recipes
```

`just check` does not run everything CI runs; [CONTRIBUTING.md](CONTRIBUTING.md#everyday-commands)
lists the rest.

## Support

Spruit has one maintainer, and nobody else can merge a change or make a release. If the maintainer is
away, merges, releases and official answers wait. The licences let anybody carry on from a copy of this repository, which holds
the specification, the test data and the code. Once there are releases, only the newest version of each package
gets fixes ([decision 0102](docs/decisions/0102-which-versions-get-fixes.md)).

## Contributing

See [CONTRIBUTING.md](CONTRIBUTING.md). By contributing you agree that your contributions are
licensed as described below. Report security vulnerabilities privately, as
[SECURITY.md](SECURITY.md) describes, and follow the [code of conduct](CODE_OF_CONDUCT.md). To
ask a question, search the existing issues first; if none covers it, open one with the
[Question template](https://github.com/pcshrosbree/spruit/issues/new?template=question.md).

## Licence

Copyright (c) 2026 Peter Shrosbree and the Spruit contributors.

Each language follows its own ecosystem's usual licence
([decision 0003](docs/decisions/0003-licensing.md)).

**.NET** — everything under [`dotnet/`](dotnet/), including the NuGet packages, is licensed
under the MIT licence ([dotnet/LICENSE](dotnet/LICENSE)).

**Rust and everything else** — the Rust crates under [`rust/`](rust/), and the specification,
test data, spikes, tools and documentation, are licensed under either of

- Apache License, Version 2.0 ([LICENSE-APACHE](LICENSE-APACHE) or
  <https://www.apache.org/licenses/LICENSE-2.0>)
- MIT licence ([LICENSE-MIT](LICENSE-MIT) or <https://opensource.org/licenses/MIT>)

at your option.

**Third-party material** keeps its own licence and is not covered by the grants above:

- the IBM Plex fonts in [`docs/site/template/public/fonts/`](docs/site/template/public/fonts/),
  under the SIL Open Font License 1.1 ([OFL.txt](docs/site/template/public/fonts/OFL.txt));
- [CODE_OF_CONDUCT.md](CODE_OF_CONDUCT.md), adapted from the Contributor Covenant 2.1, under the
  Creative Commons Attribution 4.0 International licence (CC BY 4.0);
- the deflate decompressor, `miniz.rs` and the folder `miniz/` in `rust/crates/spruit-eventhubs/src/capture/`,
  adapted from miniz_oxide, under MIT OR Apache-2.0
  ([THIRD-PARTY-NOTICES.md](rust/crates/spruit-eventhubs/THIRD-PARTY-NOTICES.md)).

Unless you explicitly state otherwise, any contribution intentionally submitted for inclusion in
`dotnet/` by you shall be licensed under the MIT licence, and any other contribution
intentionally submitted for inclusion in the work by you, as defined in the Apache-2.0 licence,
shall be dual licensed as above, without any additional terms or conditions. For `dotnet/`, a
contribution is any work of authorship, including changes and additions to existing work, that
its copyright owner, or someone authorised to submit it on the owner's behalf, intentionally
submits for inclusion there. A change to third-party material, such as the fonts
or the code of conduct, keeps that material's licence and is not covered by either grant.
