//! Reads one Capture file from a local disk. The documentation site shows the region below.
//!
//! Usage: `cargo run --example read_file -- PATH`

#![expect(clippy::print_stdout, reason = "printing is what the example does")]

use std::error::Error;

// <print-events>
// Before you use this in production: https://pcshrosbree.github.io/spruit/samples/read-file.html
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
// </print-events>

fn main() -> Result<(), Box<dyn Error>> {
    let path = std::env::args_os()
        .nth(1)
        .ok_or("give the path of a Capture file")?;
    print_events(Path::new(&path))?;
    Ok(())
}
