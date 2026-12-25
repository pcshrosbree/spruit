//! Keeps the events before the first fault of a damaged file, and reports the fault. The documentation site shows the region below.
//!
//! Usage: `cargo run --example keep_good_events -- PATH`

#![expect(clippy::print_stdout, reason = "a sample shows its result")]

use std::error::Error;

// <keep-good-events>
use std::path::Path;

use spruit_eventhubs::{LocalCaptureFile, ReadError};

fn print_good_events(path: &Path) -> Result<(), ReadError> {
    // The events borrow from their block, so the program keeps the blocks.
    let mut good = Vec::new();
    let mut fault = None;
    for block in LocalCaptureFile::open(path)?.blocks() {
        match block {
            Ok(block) => good.push(block),
            Err(ReadError::Capture(error)) => fault = Some(error),
            // A fault of the disk, for example. Another try can succeed.
            Err(error) => return Err(error),
        }
    }

    let count: usize = good.iter().map(|block| block.events().count()).sum();
    println!("{count} good events");
    if let Some(error) = fault {
        println!("fault: {:?}", error.kind());
        if let Some(last) = error.last_sequence_number() {
            println!("last good event: {last}");
        }
    }
    Ok(())
}
// </keep-good-events>

fn main() -> Result<(), Box<dyn Error>> {
    let path = std::env::args_os()
        .nth(1)
        .ok_or("give the path of a Capture file")?;
    print_good_events(Path::new(&path))?;
    Ok(())
}
