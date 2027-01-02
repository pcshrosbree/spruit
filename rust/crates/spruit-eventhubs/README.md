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

# spruit-eventhubs

**Read an Azure Event Hubs Capture file: one block at a time, from a disk or from memory.**

> **Early development, and not on crates.io yet.** Nothing that a program can use reads from Azure Storage or from the hub yet. A first version of both is built inside, and [not yet exposed](#what-is-coming).

An event hub keeps its events for a limited time. With Event Hubs Capture switched on, those that it saves live on in files in
Azure Storage, for as long as you keep the files. The newest events may be in the hub alone. So a program that needs both has two sources to read, and
a join between them to get right. [Spruit](https://pcshrosbree.github.io/spruit/) is being built to be that join: one continuous
stream for each partition. This crate starts with the files.

## What you can do with it today

- **Get events, not Avro records.** Each has a sequence number and a time in UTC. If they are there, you also get its body, its partition key,
  the fields of its message, such as an id, and its properties and annotations with the types that Capture kept. `event.dropped()` names
  the keys whose values were lost, if Spruit can tell. For one property, `event.find_property(name)` says whether it is there, absent, or was
  dropped.
- **Log an event without its contents.** Its `Debug` text shows only its number and its time.
- **Keep what is good in a damaged file.** The events that Spruit can read before the fault come first. Then a `ReadError::Capture`
  says what is wrong, with the sequence number of the last event that you got, if there was one.
- **Read a local file that is larger than the memory.** Spruit decodes one block at a time. A file that you have in memory works too, with
  `CaptureFile::open`.
- **Test your own code without Azure.** A small Capture file with invented events is enough.

## Try it

In a new project (`cargo new`, with Rust 1.100 or newer), add the crate. Without the parts for Azure Storage, which nothing public uses yet, it
brings only seven other crates:

```sh
cargo add spruit-eventhubs --git https://github.com/pcshrosbree/spruit --no-default-features
```

Put [`readings.avro`](https://github.com/pcshrosbree/spruit/raw/main/testdata/samples/readings.avro), a small file of invented events, into
the project's folder, and this into `src/main.rs`:

```rust,no_run
use spruit_eventhubs::{LocalCaptureFile, ReadError};

fn main() -> Result<(), ReadError> {
    for block in LocalCaptureFile::open("readings.avro")?.blocks() {
        // An error ends the read here. The events before it are printed already.
        let block = block?;
        for event in block.events() {
            println!("{} {}", event.sequence_number(), event.enqueued_time());
        }
    }
    Ok(())
}
```

`cargo run` prints:

```text
101 2026-12-17T22:21:14.123Z
102 2026-12-17T22:21:15.123Z
103 2026-12-17T22:21:16.123Z
104 2026-12-17T22:21:17.123Z
107 2026-12-17T22:21:20.123Z
108 2026-12-17T22:21:21.123Z
```

The numbers rise, but not always by one. A missing number alone doesn't mean that an event was lost.

An event borrows from its block. To keep an event, keep the block, or copy the fields that you need.

**More to run:** [seven samples](https://pcshrosbree.github.io/spruit/samples/), for JSON bodies, properties,
damaged files, errors, asynchronous programs and tests.

## What is coming

- **A partition as one stream,** from the oldest Capture file that is there to the newest event, with one checkpoint for both
  sources.
- **A check at every switch between the files and the hub.** Spruit looks for the last event that it gave you in the other source. If it can't
  establish that nothing is missing, it stays with the source that it has, or puts a *gap item* into the stream before it goes on, or ends
  the read with an error. Some losses can't be noticed.
- **A start where you want it:** the oldest event, only new events, a time, a sequence number, an offset or a checkpoint.
- **An identifier and a counter in each event,** for a program that has to know whether an event is missing or came twice. We plan that
  Spruit writes both when it sends, and checks them when it reads. The first release requires a .NET writer. When a Rust writer will
  ship is open. Today, [spruit-envelopes](https://github.com/pcshrosbree/spruit/tree/main/rust/crates/spruit-envelopes)
  reads them, and numbers the events that a program sends with a client of its own.

**Built, not yet exposed:** some parts of the reader are in this crate already, with tests, and no program can call them yet. There is code that

- reads a partition's files one after the other from memory;
- signs in to Azure Storage, renews the token in time, and gets the files of a partition from there, one after the other and part by part;
- makes an event from the bytes of a live message;
- asks a hub over HTTPS how far a partition goes, and reads the answer;
- opens an encrypted connection to a hub, with AMQP on it;
- gets a token for the hub from your credential, hands it to the hub on that connection, and tries to renew it before it runs out;
- receives the messages of one partition from a hub, and tries to open the hub again after a break;
- turns the live messages of a partition into events and gap items, by themselves or behind Capture files. A read of both gets every file that it needs from storage, wherever it starts;
- gives the place behind each batch of events, from which a later read can go on. Before its first event, a read can say where a later one would begin, but for a read of stored files alone.

In [one run on Azure](https://github.com/pcshrosbree/spruit/blob/main/spikes/results/rust-first-read-run.md), an earlier version read files from a real storage account, but the receiver didn't open. The library has been changed since. In [a second run](https://github.com/pcshrosbree/spruit/blob/main/spikes/results/rust-second-read-run.md), the receiver gave events from a real hub.

The [roadmap](https://github.com/pcshrosbree/spruit/blob/main/ROADMAP.md#where-to-start) shows how far each part is. What the reader will promise, and
what it can't, is in [What Spruit promises about delivery](https://pcshrosbree.github.io/spruit/guide/delivery.html).

## Good to know

- **Keep the file unchanged for as long as you use its `LocalCaptureFile`.** Spruit notices only some changes. Others can go unnoticed, or look
  like damage.
- **A file that was cut off exactly between two blocks looks whole.** And one file can't tell you whether events are missing before or after
  it.
- **Keep secrets out of the file's path.** An error can show the path. Spruit removes what looks like a secret, but can't find every one.
- **Opening and reading a local file block the thread,** and decoding keeps it busy. In an asynchronous program, do it all on another
  thread, for example inside tokio's `spawn_blocking`.
- **Limit the memory of a program that reads files from others.** A crafted file of less than 1 MB can need about 700 MiB. If memory
  runs out, the process can end without an error from Spruit.
- **The default feature `storage`** brings more than 120 crates, and on Linux and macOS it needs a C compiler. Nothing public uses it yet, so
  `--no-default-features` costs you nothing today.

[All the limits, and what happens at each](https://pcshrosbree.github.io/spruit/guide/limits.html)

## Help and feedback

- [Documentation](https://pcshrosbree.github.io/spruit/) and [API reference](https://pcshrosbree.github.io/spruit/api/)
- [Questions and faults](https://github.com/pcshrosbree/spruit/issues), and [how to contribute](https://github.com/pcshrosbree/spruit/blob/main/CONTRIBUTING.md)
- [Report a vulnerability in private](https://github.com/pcshrosbree/spruit/blob/main/SECURITY.md)
- [Changes](https://github.com/pcshrosbree/spruit/blob/main/rust/crates/spruit-eventhubs/CHANGELOG.md)
- For .NET, there is [Spruit.EventHubs](https://github.com/pcshrosbree/spruit/tree/main/dotnet/src/Spruit.EventHubs).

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
