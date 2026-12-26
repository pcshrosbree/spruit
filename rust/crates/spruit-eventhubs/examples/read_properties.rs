//! Reads the properties of events, with their types, and the fields of the message. The documentation site shows the region below.
//!
//! Usage: `cargo run --example read_properties -- PATH`

#![expect(clippy::print_stdout, reason = "a sample shows its result")]

use std::error::Error;

// <properties>
// Before you use this in production: https://pcshrosbree.github.io/spruit/samples/read-properties.html
use std::path::Path;

use spruit_eventhubs::{LocalCaptureFile, PropertyValue, ReadError};

fn print_properties(path: &Path) -> Result<(), ReadError> {
    for block in LocalCaptureFile::open(path)?.blocks() {
        let block = block?;
        for event in block.events() {
            // Fields of the message have a name and a type of their own. One that the sender left out is `None`.
            let fields = event.fields();
            println!(
                "{} id: {}, content type: {}",
                event.sequence_number(),
                fields.message_id().unwrap_or("-"),
                fields.content_type().unwrap_or("-")
            );

            // The sender's own properties: each value knows its type.
            for (key, value) in event.properties().iter() {
                match value {
                    PropertyValue::Long(number) => println!("  {key} (Long): {number}"),
                    PropertyValue::Double(number) => println!("  {key} (Double): {number}"),
                    PropertyValue::String(text) => println!("  {key} (String): {text}"),
                    PropertyValue::Bytes(bytes) => {
                        println!("  {key} (Bytes): {} bytes", bytes.len())
                    }
                    PropertyValue::Null => println!("  {key} (Null): null"),
                }
            }

            // One property, if the event has it and it is a double.
            if let Some(PropertyValue::Double(charge)) = event.properties().get("battery") {
                println!("  the battery is {:.0} % full", charge * 100.0);
            }
        }
    }
    Ok(())
}
// </properties>

fn main() -> Result<(), Box<dyn Error>> {
    let path = std::env::args_os()
        .nth(1)
        .ok_or("give the path of a Capture file")?;
    print_properties(Path::new(&path))?;
    Ok(())
}
