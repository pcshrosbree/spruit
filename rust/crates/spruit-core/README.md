<p align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="https://raw.githubusercontent.com/pcshrosbree/spruit/main/assets/social/spruit-linkedin-cover-1128x191-dark.png">
    <img alt="Spruit: multiple sources, one continuous stream. Event Hubs Capture and a live feed join into one stream." src="https://raw.githubusercontent.com/pcshrosbree/spruit/main/assets/social/spruit-linkedin-cover-1128x191.png" width="100%">
  </picture>
</p>

[![CI](https://github.com/pcshrosbree/spruit/actions/workflows/ci.yml/badge.svg?branch=main)](https://github.com/pcshrosbree/spruit/actions/workflows/ci.yml)
[![Documentation](https://img.shields.io/badge/docs-site-17625A)](https://pcshrosbree.github.io/spruit/)
[![Rust 1.100+](https://img.shields.io/badge/rust-1.100%2B-885037?logo=rust)](https://github.com/pcshrosbree/spruit/blob/main/docs/decisions/0006-rust-toolchain-and-msrv.md)
[![Licence: MIT OR Apache-2.0](https://img.shields.io/badge/licence-MIT%20OR%20Apache--2.0-17625A)](#licence)

# spruit-core

**What a stream of events is, and how several become one, whatever the event broker. There is nothing to call in it yet.**

> **Early development, and not on crates.io yet.** To read a Capture file today, take
> [spruit-eventhubs](https://github.com/pcshrosbree/spruit/tree/main/rust/crates/spruit-eventhubs). It works without this crate.

[Spruit](https://pcshrosbree.github.io/spruit/) is being built to read each partition of an Azure event hub as one continuous stream: old events from the files
that Event Hubs Capture writes, recent ones live from the hub. This crate is for the parts of that which don't depend on Event Hubs.

## What is coming

- **The items of a stream:** batches of events, watermarks, switches between the files and the hub, and gaps.
- **Partition groups:** a set of partitions, merged into one stream. The same events from the same checkpoints come in the same order again, unless
  the group goes on without a partition that stalls.
- **Coordination and checkpoints:** the interfaces with which several copies of a service divide the groups among them, and save the positions
  of all partitions of a group together.

The [roadmap](https://github.com/pcshrosbree/spruit/blob/main/ROADMAP.md) has the order of the parts, and [Partition groups and
merge](https://pcshrosbree.github.io/spruit/concepts/groups-and-merge.html) explains the design.

## Help and feedback

- [Documentation](https://pcshrosbree.github.io/spruit/)
- [Questions and faults](https://github.com/pcshrosbree/spruit/issues), and [how to contribute](https://github.com/pcshrosbree/spruit/blob/main/CONTRIBUTING.md)
- [Report a vulnerability in private](https://github.com/pcshrosbree/spruit/blob/main/SECURITY.md)
- For .NET, there is [Spruit.Core](https://github.com/pcshrosbree/spruit/tree/main/dotnet/src/Spruit.Core).

## Licence

Copyright (c) 2026 Peter Shrosbree and the Spruit contributors.

Licensed under either of

- Apache License, Version 2.0 ([LICENSE-APACHE](https://github.com/pcshrosbree/spruit/blob/main/LICENSE-APACHE))
- MIT licence ([LICENSE-MIT](https://github.com/pcshrosbree/spruit/blob/main/LICENSE-MIT))

at your option.

Unless you explicitly state otherwise, any contribution intentionally submitted
for inclusion in the work by you, as defined in the Apache-2.0 licence, shall
be dual licensed as above, without any additional terms or conditions.
A change to third-party material keeps that material's licence.
