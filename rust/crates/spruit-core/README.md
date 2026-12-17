# spruit-core

The broker-independent core of [Spruit](https://github.com/pcshrosbree/spruit),
a client library that reads an event broker partition as one continuous
stream: history from the broker's archive, then recent events live.

**Status: skeleton.** The crate has no public API yet.

## What it will hold

- The event type, shared by every source and held in Arrow arrays.
- Stream items: event batches, watermarks, mode changes and gaps.
- Partition groups and the deterministic merge of a group into one stream.
- The interfaces for coordination and for checkpoint stores.

Connectors such as `spruit-eventhubs` build on this crate.

## Licence

Licensed under either of

- Apache License, Version 2.0 ([LICENSE-APACHE](https://github.com/pcshrosbree/spruit/blob/main/LICENSE-APACHE))
- MIT licence ([LICENSE-MIT](https://github.com/pcshrosbree/spruit/blob/main/LICENSE-MIT))

at your option.

Unless you explicitly state otherwise, any contribution intentionally submitted
for inclusion in the work by you, as defined in the Apache-2.0 licence, shall
be dual licensed as above, without any additional terms or conditions.
