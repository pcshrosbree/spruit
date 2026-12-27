![Spruit: multiple sources, one continuous stream. Event Hubs Capture and a live feed join into one stream.](https://raw.githubusercontent.com/pcshrosbree/spruit/main/assets/social/spruit-linkedin-cover-1128x191.png)

[![CI](https://github.com/pcshrosbree/spruit/actions/workflows/ci.yml/badge.svg?branch=main)](https://github.com/pcshrosbree/spruit/actions/workflows/ci.yml)
[![Documentation](https://img.shields.io/badge/docs-site-17625A)](https://pcshrosbree.github.io/spruit/)
[![.NET 10 and 11](https://img.shields.io/badge/.NET-10%20%7C%2011-885037?logo=dotnet)](https://github.com/pcshrosbree/spruit/blob/main/docs/decisions/0005-dotnet-sdk-and-targets.md)
[![Licence: MIT](https://img.shields.io/badge/licence-MIT-17625A)](#licence)

# Spruit.Core

**What a stream of events is, and how several become one, whatever the event broker. There is nothing to call in it yet.**

> **Early development, and not on NuGet yet.** To read a Capture file today, take
> [Spruit.EventHubs](https://github.com/pcshrosbree/spruit/tree/main/dotnet/src/Spruit.EventHubs). It brings this package along.

[Spruit](https://pcshrosbree.github.io/spruit/) is being built to read each partition of an Azure event hub as one continuous stream: old events from the files
that Event Hubs Capture writes, recent ones live from the hub. This package is for the parts of that which don't depend on Event Hubs.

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
- For Rust, there is [spruit-core](https://github.com/pcshrosbree/spruit/tree/main/rust/crates/spruit-core).

## Licence

Spruit's .NET packages are licensed under the [MIT licence](https://github.com/pcshrosbree/spruit/blob/main/dotnet/LICENSE).
