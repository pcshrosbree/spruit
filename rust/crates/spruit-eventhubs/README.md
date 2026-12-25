# spruit-eventhubs

This crate is the Azure Event Hubs connector of
[Spruit](https://github.com/pcshrosbree/spruit). It is designed to read one
Event Hubs partition as a single continuous stream. Old events come from the
blobs that Event Hubs Capture writes to Azure Storage, and recent events from
the hub over AMQP 1.0. The switch between the two is automatic, and each switch
yields a mode-change item, which the consumer may ignore.

**Status: early development.** So far the crate reads one Capture file that a
program holds in memory. Nothing in it reads from Azure Storage or from the hub
yet.

```rust,no_run
use spruit_eventhubs::{CaptureFile, ReadError};

fn print_events(file: &[u8]) -> Result<(), ReadError> {
    for block in CaptureFile::open(file)?.blocks() {
        // After a fault, this returns the error. The events before it have been printed.
        let block = block?;
        for event in block.events() {
            println!("{} {}", event.sequence_number(), event.enqueued_time());
        }
    }
    Ok(())
}
```

A time prints as a date and time in UTC, such as `2026-12-17T22:21:14.123Z`.

Decoding keeps its thread busy and never waits. In an asynchronous program, do it
on another thread if the file is large, for example inside tokio's
`spawn_blocking`: move the bytes in there, open the file there, and go through its
blocks there.

The decoder has limits, so that a damaged or hostile file cannot make it use memory
without bound. A sound file can go over one too, for instance with a very large
block. The read then ends with a `ReadError::Capture` of the kind
`CaptureErrorKind::LimitExceeded`. A program cannot set the limits yet.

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
