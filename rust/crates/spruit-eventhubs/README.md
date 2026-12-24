# spruit-eventhubs

This crate is the Azure Event Hubs connector of
[Spruit](https://github.com/pcshrosbree/spruit). It is designed to read one
Event Hubs partition as a single continuous stream. Old events come from the
blobs that Event Hubs Capture writes to Azure Storage, and recent events from
the hub over AMQP 1.0. The switch between the two is automatic, and each switch
yields a mode-change item, which the consumer may ignore.

**Status: skeleton.** The only public types are those of the error for a
Capture file that is refused. No public call gives it yet.

## What it will hold

- The archive reader: blob listing, a per-blob index, ranged reads and an Avro
  decoder for the Capture record schema.
- The live reader: an AMQP 1.0 receiver on one partition.
- The seam logic. Each switch between archive and live is a seam. At every
  seam, the connector will check for overlap. Whenever it cannot prove
  continuity, it will yield a gap item: the stream item that reports a break
  to the consumer.

The connector will yield the stream items defined in `spruit-core`.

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

The deflate decompressor is adapted from [miniz_oxide](https://github.com/Frommi/miniz_oxide), under
MIT OR Apache-2.0. Its notices are in
[THIRD-PARTY-NOTICES.md](https://github.com/pcshrosbree/spruit/blob/main/rust/crates/spruit-eventhubs/THIRD-PARTY-NOTICES.md).
