# spruit-core

This crate is the broker-independent core of
[Spruit](https://github.com/pcshrosbree/spruit). Spruit is a client library that
reads an event broker partition as one continuous stream: first the history
in the broker's stored files, then recent events read live from the broker.

**Status: skeleton.** The crate has no public API yet.

## What it will hold

- What every event has, whatever its broker: a position, a time and a body. A
  connector's event has more fields, and the core passes it on whole. An event is
  a view into a batch that owns its memory.
- Stream items: event batches, watermarks, mode changes (switches between the
  files and the live broker) and gaps.
- Partition groups (sets of partitions) and the deterministic merge of each
  group's streams into one stream.
- The interfaces for coordination and for checkpoint stores.

Connectors such as `spruit-eventhubs` will build on this crate.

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
