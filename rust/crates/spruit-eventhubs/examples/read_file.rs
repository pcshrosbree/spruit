//! Reads one Capture file that the program holds in memory. The documentation site shows the region below.
//!
//! Usage: `cargo run --example read_file -- PATH`

#![expect(clippy::print_stdout, reason = "printing is what the example does")]

use std::error::Error;

// <print-events>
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
// </print-events>

fn main() -> Result<(), Box<dyn Error>> {
    let path = std::env::args_os()
        .nth(1)
        .ok_or("give the path of a Capture file")?;
    print_events(&std::fs::read(path)?)?;
    Ok(())
}
