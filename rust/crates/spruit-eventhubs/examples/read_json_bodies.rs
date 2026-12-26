//! Reads the bodies of events as JSON. The documentation site shows the region below.
//!
//! Usage: `cargo run --example read_json_bodies -- PATH`

#![expect(clippy::print_stdout, reason = "a sample shows its result")]

use std::error::Error;

// <json-bodies>
// Before you use this in production: https://pcshrosbree.github.io/spruit/samples/read-json-bodies.html
use std::path::Path;

use serde_json::Value;
use spruit_eventhubs::LocalCaptureFile;

fn print_bodies(path: &Path) -> Result<(), Box<dyn Error>> {
    for block in LocalCaptureFile::open(path)?.blocks() {
        let block = block?;
        for event in block.events() {
            let number = event.sequence_number();
            match event.body() {
                None => println!("{number} no body"),
                Some([]) => println!("{number} an empty body"),
                Some(bytes) => {
                    let body: Value = serde_json::from_slice(bytes)?;
                    let sensor = body["sensor"].as_str().ok_or("no sensor")?;
                    let celsius = body["celsius"].as_f64().ok_or("no temperature")?;
                    println!("{number} {sensor}: {celsius} degrees");
                }
            }
        }
    }
    Ok(())
}
// </json-bodies>

fn main() -> Result<(), Box<dyn Error>> {
    let path = std::env::args_os()
        .nth(1)
        .ok_or("give the path of a Capture file")?;
    print_bodies(Path::new(&path))?;
    Ok(())
}
