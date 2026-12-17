# spruit-eventhubs

The Azure Event Hubs connector of
[Spruit](https://github.com/pcshrosbree/spruit). It reads one Event Hubs
partition as a single continuous stream: old events from the blobs that Event
Hubs Capture writes to Azure Storage, recent events from the hub over AMQP 1.0,
with the switch between the two invisible to the consumer.

**Status: skeleton.** The crate has no public API yet.

## What it will hold

- The archive reader: blob listing, a per-blob index, ranged reads and an Avro
  decoder for the Capture record schema.
- The live reader: an AMQP 1.0 receiver on one partition.
- The seam logic: an overlap check at every switch between archive and live,
  and a gap item whenever continuity cannot be proven.

It yields the stream items defined in `spruit-core`.

## Licence

Licensed under either of

- Apache License, Version 2.0 ([LICENSE-APACHE](https://github.com/pcshrosbree/spruit/blob/main/LICENSE-APACHE))
- MIT licence ([LICENSE-MIT](https://github.com/pcshrosbree/spruit/blob/main/LICENSE-MIT))

at your option.

Unless you explicitly state otherwise, any contribution intentionally submitted
for inclusion in the work by you, as defined in the Apache-2.0 licence, shall
be dual licensed as above, without any additional terms or conditions.
