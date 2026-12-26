# spruit-eventhubs

This crate is the Azure Event Hubs connector of
[Spruit](https://github.com/pcshrosbree/spruit). It is designed to read one
Event Hubs partition as a single continuous stream. Old events come from the
blobs that Event Hubs Capture writes to Azure Storage, and recent events from
the hub over AMQP 1.0. The switch between the two is automatic, and each switch
yields a mode-change item, which the consumer may ignore.

**Status: early development.** So far the crate reads one Capture file, from a
local disk or from bytes that a program supplies. Nothing in it reads from Azure
Storage or from the hub yet.

```rust,no_run
use std::path::Path;

use spruit_eventhubs::{LocalCaptureFile, ReadError};

fn print_events(path: &Path) -> Result<(), ReadError> {
    for block in LocalCaptureFile::open(path)?.blocks() {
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

`LocalCaptureFile` decodes one block of the file at a time, so the file can be
larger than the memory. It must not change while the program uses it: Spruit
notices only some changes. If the disk fails where the next block is, the read ends
with `ReadError::Io`, after the events before it. `CaptureFile::open` reads a file
whose bytes are all in memory, in the same way.

Reading a local file blocks its thread, and decoding keeps it busy. In an
asynchronous program, do both on another thread, for example inside tokio's
`spawn_blocking`: open the file there, and go through its blocks there.

The decoder has limits, so the memory that a damaged or hostile file can make it
use is bounded. The bound is not tight: a crafted file of less than 1 MB can need
about 700 MiB. If the system refuses memory for the schema's text, a block's data
or the events, the read ends with `ReadError::OutOfMemory`. If one of a few small
allocations fails, the process ends instead. Linux can also kill the process if
it goes over a container's memory limit.

A sound file can go over a limit too, for instance with a very large block. The
read then ends with a `ReadError::Capture` of the kind
`CaptureErrorKind::LimitExceeded`. A program cannot set the limits yet.

## What it will hold

- The file reader: blob listing, a per-blob index, ranged reads and an Avro
  decoder for the Capture record schema.
- The live reader: an AMQP 1.0 receiver on one partition.
- The seam logic. Each switch between files and live is a seam. At every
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
