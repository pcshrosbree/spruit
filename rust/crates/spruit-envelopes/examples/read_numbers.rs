//! Reads the numbers that senders gave the events of a Capture file. The README shows everything from the first `use` on.
//!
//! Usage: `cargo run --example read_numbers -- PATH`

#![expect(clippy::print_stdout, reason = "printing is what the example does")]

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
