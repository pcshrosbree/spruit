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

# spruit-envelopes

**Give the events that your program sends an identifier and a number. Read them from an event, and check that they are undamaged.**

> **Early development, and not on crates.io yet.** This crate sends nothing by itself. A first step of the
> check for missing and repeated events is built inside it, but no program can use that yet.

An event hub numbers its events, but those numbers can have holes when nothing is missing, and an event that was sent twice gets two of
them. Only the sender knows what it sent. So a sender can give each event an identifier and a number of its own, in the
form of a [CloudEvent](https://cloudevents.io/) with a check value. [The format](https://github.com/pcshrosbree/spruit/blob/main/spec/envelopes.md)
is open, and any sender can write it. This crate finds these fields in an event and tells you what they say. It also makes
them for [the events that your program sends](#number-your-events).

## What you can do with it today

- **Tell four kinds of event apart:** one with a number, another CloudEvent, one whose fields are wrong, and any other event. They can be mixed
  in one partition.
- **Get the sender's values:** the run, the number in it, the type, the source, the identifier and the partition key.
- **Notice damage.** The check value covers the fields that a check for losses needs. If it doesn't fit, the event counts as failed, with
  the reason.
- **Use it with any reader of events.** It asks your program for a property by its name, and knows nothing of where the event came
  from. Without its feature `numbering`, this crate has no dependency.
- **Read values that came through Kafka's endpoint.** They arrive as bytes, and with another prefix. Both are understood.
- **Read events from strangers.** Whatever an event holds, the read gives one of the four results and doesn't panic. It looks up 34 names at most, and
  at most 22 for an event that has none of the fields. It makes no copy of a text.

## Try it

In a new project (`cargo new`, with Rust 1.100 or newer), add this crate, and the one that reads Capture files:

```sh
cargo add spruit-envelopes --git https://github.com/pcshrosbree/spruit
cargo add spruit-eventhubs --git https://github.com/pcshrosbree/spruit --no-default-features
```

[`numbered.avro`](https://github.com/pcshrosbree/spruit/raw/main/testdata/samples/numbered.avro) is a small Capture file of invented
events. Put it into the project's folder, and this into `src/main.rs`:

```rust,no_run
use std::error::Error;

use spruit_envelopes::{Envelope, Property, read};
use spruit_eventhubs::{EventHubsEvent, FoundProperty, LocalCaptureFile, PropertyValue};

/// Tells `read` what the event has under a name.
fn look_up<'b>(event: &EventHubsEvent<'b>, name: &str) -> Property<'b> {
    match event.find_property(name) {
        FoundProperty::Present(PropertyValue::String(text)) => Property::Text(text),
        FoundProperty::Present(PropertyValue::Bytes(bytes)) => Property::Bytes(bytes),
        FoundProperty::Absent | FoundProperty::Present(PropertyValue::Null) => Property::Absent,
        FoundProperty::Dropped
        | FoundProperty::Present(PropertyValue::Long(_) | PropertyValue::Double(_)) => {
            Property::NotText
        }
    }
}

fn print_event(event: &EventHubsEvent<'_>) {
    let place = event.sequence_number();
    // The sender chose the source, so escape it before you print it.
    match read(event.fields().content_type(), |name| look_up(event, name)) {
        Envelope::Numbered(numbered) => {
            let source = numbered.fields().source().escape_debug();
            println!("{place}: number {} from {source}", numbered.number());
        }
        Envelope::OtherCloudEvent(other) => {
            let source = other.source().escape_debug();
            println!("{place}: another CloudEvent, from {source}");
        }
        Envelope::Failed(failure) => println!("{place}: can't tell: {failure:?}"),
        Envelope::Ordinary => println!("{place}: ordinary"),
    }
}

fn main() -> Result<(), Box<dyn Error>> {
    let path = std::env::args_os()
        .nth(1)
        .ok_or("give the path of a Capture file")?;
    for block in LocalCaptureFile::open(path)?.blocks() {
        for event in block?.events() {
            print_event(&event);
        }
    }
    Ok(())
}
```

Run it with the file's path:

```sh
cargo run -- numbered.avro
```

It prints:

```text
201: number 1 from /greenhouse/north
202: number 2 from /greenhouse/north
203: number 3 from /greenhouse/north
204: ordinary
205: can't tell: WrongCheckValue
206: can't tell: NotText
```

In event 205, the source was changed after the check value was made. Event 206 has one of the fields twice, so the reader of the file
dropped its value.

## Number your events

Your program sends by itself, with a client of its own. An `EventNumbering` gives each event its number and its other fields, and learns
from your function how each send ended. Make one for each partition to which you send, and keep it for as long as the program runs.

This whole program has a stand-in for the client, so it sends nothing. Put your own client in its place:

```rust
use std::collections::VecDeque;
use std::error::Error;
use std::pin::pin;
use std::task::{Context, Poll, Waker};

use spruit_envelopes::{Added, EnvelopeDetails, EventNumbering, SendOutcome};

/// Stands in for the message of your client.
#[derive(Default)]
struct Message {
    body: Vec<u8>,
    content_type: String,
    properties: Vec<(String, String)>,
}

/// Stands in for the batch of your client. This one has room for two events.
struct HubBatch {
    partition_id: String,
    messages: Vec<Message>,
}

impl HubBatch {
    fn for_partition(partition_id: &str) -> Self {
        Self {
            partition_id: partition_id.into(),
            messages: Vec::new(),
        }
    }

    fn try_add(&mut self, message: Message) -> bool {
        let has_room = self.messages.len() < 2;
        if has_room {
            self.messages.push(message);
        }
        has_room
    }
}

/// Stands in for your client. A real one returns `Ok` only when the hub has confirmed the batch.
struct Client;

impl Client {
    async fn send(&self, batch: &HubBatch) -> Result<(), String> {
        println!(
            "{} events to partition {}",
            batch.messages.len(),
            batch.partition_id
        );
        Ok(())
    }
}

async fn send_all(mut waiting: VecDeque<(&str, &str)>) -> Result<(), Box<dyn Error + Send + Sync>> {
    let client = Client;
    let mut numbering = EventNumbering::new("3");
    while !waiting.is_empty() {
        let mut hub_batch = HubBatch::for_partition(numbering.partition_id());
        let mut batch = numbering.begin_batch()?;
        while let Some((pump, json)) = waiting.front() {
            let details = EnvelopeDetails {
                event_type: "com.example.reading",
                source: "/plant-7/line-2",
                partition_key: Some(pump),
                content_type: Some("application/json"),
                ..EnvelopeDetails::default()
            };
            // The message gets the content type from above, and all properties of the envelope.
            let added = batch.add(&details, [], |envelope| {
                let mut message = Message {
                    body: json.as_bytes().to_vec(),
                    content_type: "application/json".into(),
                    ..Message::default()
                };
                let properties = envelope.iter();
                message
                    .properties
                    .extend(properties.map(|(name, text)| (name.into(), text.into())));
                hub_batch.try_add(message)
            });
            match added {
                Ok(Added::InBatch) => {}
                // It goes into the next batch.
                Ok(Added::NoRoom) if !hub_batch.messages.is_empty() => break,
                Ok(Added::NoRoom) => println!("too large"),
                Err(refusal) => println!("refused: {refusal}"),
            }
            waiting.pop_front();
        }
        match batch.send(async || client.send(&hub_batch).await).await? {
            SendOutcome::NothingSent => println!("nothing to send"),
            SendOutcome::Confirmed => println!("confirmed"),
        }
    }

    // The program stops, and tells the readers that no higher number follows.
    let mut hub_batch = HubBatch::for_partition(numbering.partition_id());
    let outcome = numbering
        .end_run(async |event| {
            let properties = event.envelope.iter();
            let is_added = hub_batch.try_add(Message {
                body: event.body.to_vec(),
                content_type: event.content_type.into(),
                properties: properties
                    .map(|(name, text)| (name.into(), text.into()))
                    .collect(),
            });
            if !is_added {
                return Err("no room for the closing event".into());
            }
            client.send(&hub_batch).await
        })
        .await?;
    println!("the end: {outcome:?}");
    Ok(())
}

fn main() -> Result<(), Box<dyn Error + Send + Sync>> {
    let waiting = VecDeque::from([
        ("pump-1", r#"{"bar":4.1}"#),
        ("pump-2", "{}"),
        ("pump-1", "{}"),
    ]);
    // Your program awaits this in its runtime. The stand-in never waits, so here one poll is enough.
    match pin!(send_all(waiting)).poll(&mut Context::from_waker(Waker::noop())) {
        Poll::Ready(result) => result,
        Poll::Pending => Err("the stand-in never waits".into()),
    }
}
```

What your program has to do right:

- **Send each batch to the object's partition by its id,** and without a key for the hub. Otherwise the hub can spread one run over several
  partitions, and readers report losses that never were.
- **Return `Ok` from the function that sends only if the hub has confirmed the batch.** To try again, do it inside that function, always with
  the same batch.
- **After `NotKnown`, don't send that batch once more.** Nobody knows whether the hub has it. The next batch begins a new run, and its
  first event says how the earlier one ended.
- **If you drop the future of a send, for example at a time limit, treat the events as *not known* too.**
- **Give the message the same content type and the same properties of your own as you gave to `add`.** Nobody notices if they differ.
- **If a numbered batch isn't sent, throw the client's batch away.** The next one gives its numbers again.

**If your crate only reads events,** take this one with `default-features = false`. Without its feature `numbering`, this crate has no
dependency. A program can't turn the feature off if a crate in between leaves it on.

## What is coming

- **A check for missing and repeated events,** in [a package of its own](https://github.com/pcshrosbree/spruit/blob/main/docs/decisions/0173-how-a-program-uses-the-check-and-how-it-compares-events.md). It follows the numbers of each run, and reports the losses that it can find.
  It leaves an event out only if it has delivered the same one before in that read, and counts those that it leaves out.
- **A writer** that gives each event these fields when it sends. The first release requires a .NET writer. When a Rust writer will ship is
  open.

The [roadmap](https://github.com/pcshrosbree/spruit/blob/main/ROADMAP.md) shows how far each part is.

## Good to know

- **The check value is there for damage, and proves nothing about the sender.** Anybody can make a right one. Whoever can change an event on
  its way can also take the fields out, and the event then looks like one without Spruit's fields.
- **It doesn't cover the type, the body or your own properties.** The check value doesn't show a change to them.
- **The sender chose the source, the identifier, the type and the key.** They can hold any character, so escape them before you print
  them. The `Debug` texts of this crate leave them out.
- **A sender can invent as many runs as it likes.** Set a limit for the number of runs that your program remembers. If a run's name is the key of
  a `HashMap`, keep the map's standard hasher.
- **A number alone says nothing about a loss.** Each run counts from 1 by itself, and one partition can hold several runs.
- **A CloudEvent in the structured mode counts as ordinary.** It has its fields in the body, and this crate doesn't look there.

## Help and feedback

- [Documentation](https://pcshrosbree.github.io/spruit/) and [the format's page](https://github.com/pcshrosbree/spruit/blob/main/spec/envelopes.md)
- [Questions and faults](https://github.com/pcshrosbree/spruit/issues), and [how to contribute](https://github.com/pcshrosbree/spruit/blob/main/CONTRIBUTING.md)
- [Report a vulnerability in private](https://github.com/pcshrosbree/spruit/blob/main/SECURITY.md)
- [Changes](https://github.com/pcshrosbree/spruit/blob/main/rust/crates/spruit-envelopes/CHANGELOG.md)
- For .NET, there is [Spruit.Envelopes](https://github.com/pcshrosbree/spruit/tree/main/dotnet/src/Spruit.Envelopes).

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
